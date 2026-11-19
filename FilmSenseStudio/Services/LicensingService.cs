using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using FilmSense.Licensing;

namespace FilmSenseStudio.Services;

/// <summary>
/// This computer's m1 from the operating system, read without blocking the UI (licensing spec §8.4 "FS Studio at start"):
/// the start-up gate waits at most 2 s for the first read (<see cref="WaitAtStart"/>). Meanwhile, and whenever a read is
/// still running or failed less than a minute ago, <see cref="Get"/> returns null at once, so the store validates with the
/// saved id. A read that finds the id after the start-up wait raises <see cref="Found"/>, and the service validates again.
/// Nothing here throws, and no caller ever waits on a read except the start-up gate.
/// </summary>
internal sealed class StartupMachineId
{
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(60);
    private readonly Func<string?> _read;
    private readonly object _gate = new();
    private Task? _inFlight;
    private string? _id;
    private long _failedAt = long.MinValue;   // Environment.TickCount64 of the last failed read
    private bool _startupOver;

    public StartupMachineId(Func<string?> read) => _read = read ?? throw new ArgumentNullException(nameof(read));

    /// <summary>Raised (on a background thread) when a read that ended after the start-up wait found the id.</summary>
    public event Action? Found;

    /// <summary>m1 when a read found it; null while none has (the store then uses the saved id).</summary>
    public string? Get()
    {
        if (Volatile.Read(ref _id) is { } id) return id;
        lock (_gate)
        {
            if (_id != null) return _id;
            if (_inFlight is { IsCompleted: false }) return null;
            if (_failedAt != long.MinValue && Environment.TickCount64 - _failedAt < (long)RetryAfterFailure.TotalMilliseconds) return null;
            _inFlight = Task.Run(ReadOnce);
            return null;
        }
    }

    /// <summary>The start-up gate: starts the first read and waits for it at most <paramref name="max"/>. Returns whether
    /// the id is known now.</summary>
    public bool WaitAtStart(TimeSpan max)
    {
        Task task;
        lock (_gate) task = _inFlight ??= Task.Run(ReadOnce);
        try { task.Wait(max); }
        catch (Exception) { /* ReadOnce catches everything */ }
        lock (_gate)
        {
            _startupOver = true;
            return _id != null;
        }
    }

    private void ReadOnce()
    {
        string? id = null;
        try { id = _read(); }
        catch (Exception) { /* no id */ }
        bool notify;
        lock (_gate)
        {
            if (id != null && ClientDocuments.IsMachineId(id))
            {
                _id = id;
                _failedAt = long.MinValue;
            }
            else _failedAt = Environment.TickCount64;
            notify = _id != null && _startupOver;
        }
        if (!notify) return;
        try { Found?.Invoke(); }
        catch (Exception) { /* a listener's fault isn't the reader's */ }
    }
}

/// <summary>How FS Studio's licensing service is made: the app's from this computer (<see cref="LicensingService.InitializeForApp"/>),
/// a test's from a temporary folder, a fake clock and the in-process stub server.</summary>
internal sealed record LicensingServiceOptions
{
    /// <summary>The store's folders, clock and readers. Its ReadOsMachineId is wrapped in a <see cref="StartupMachineId"/>
    /// unless <see cref="MachineId"/> is given (then the options already read through it).</summary>
    public required LicenseStoreOptions Store { get; init; }
    public required LicensingClientOptions Client { get; init; }
    public LocalChecks? Local { get; init; }
    public StartupMachineId? MachineId { get; init; }
    /// <summary>How long the start-up gate waits for the operating system's machine id (spec §8.4: 2 s).</summary>
    public TimeSpan MachineIdWait { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>The build switch FilmSenseLicensingEnforced (spec §8.12); tests set it either way.</summary>
    public bool Enforced { get; init; } = LicensingService.BuildEnforced;
    /// <summary>Runs an action on the UI thread (the app's DispatcherQueue); tests run it in place.</summary>
    public Action<Action> Post { get; init; } = action => action();
    /// <summary>The log: a message, and the exception of a licensing fault.</summary>
    public Action<string, Exception?> Log { get; init; } = (message, ex) =>
    {
        if (ex is null) AppLog.Info(message);
        else AppLog.Error(message, ex);
    };
    /// <summary>The zone the texts' local dates and times use.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    /// <summary>The program's version, for Copy details (the User-Agent's is in <see cref="Client"/>).</summary>
    public string AppVersion { get; init; } = "0";
    /// <summary>Where the term warning the user has seen is remembered (the app's settings).</summary>
    public IDictionary<string, object>? Settings { get; init; }
    /// <summary>The scheduler's jitter (tests fix it).</summary>
    public Random? Random { get; init; }
}

/// <summary>
/// FS Studio's licensing (licensing spec §8.12, §8.12a–c), at the program's edge; no engine code calls it.
/// <list type="bullet">
/// <item><see cref="Initialize"/>: synchronous and local, with no network call, from App.OnLaunched before the first
/// window. It reads the machine id (waiting at most 2 s, §8.4), finishes outbox documents (§8.9 step 7), loads the store,
/// validates, writes lastLicensedUtc when licensed, and decides between the shell and the activation screen
/// (<see cref="StartWithShell"/>; the activation screen only while the build switch is on, §8.12a). Then it starts the
/// scheduler, whose first check runs 5 s later (§8.8).</item>
/// <item><see cref="View"/>: what the License page, the nav dot and the status bar show, re-read once a minute and after
/// every change; <see cref="Changed"/> is raised on the UI thread. A license that stops being valid in a running session
/// never interrupts it (§8.12b): the status bar and the License page show the reason, and the next start decides.</item>
/// <item>The actions of §8.8 and §8.9: <see cref="ActivateAsync"/>, <see cref="CheckInNowAsync"/>,
/// <see cref="DeactivateAsync"/>, <see cref="SaveRequestFileAsync"/>, <see cref="LoadLicenseFileAsync"/> and
/// <see cref="SaveDeactivationFileAsync"/>. On the activation screen, a successful activation, load or check raises
/// <see cref="ShellRequested"/> (the shell opens without a restart).</item>
/// <item>An unexpected exception in licensing code (a bug, not a refusal) never locks out a computer licensed at a start
/// within the last 30 days (§8.12c): it is logged, FS Studio opens, and the License page says so with Copy details.</item>
/// </list>
/// There is no feature gate inside the app: the only gate is at start.
/// </summary>
internal sealed class LicensingService : IDisposable
{
    /// <summary>The build switch FilmSenseLicensingEnforced (spec §8.12), compiled in as FS_LICENSING_ENFORCED: false in Debug
    /// and in every release before launch step L7. Never read from settings or the environment.</summary>
#if FS_LICENSING_ENFORCED
    public static readonly bool BuildEnforced = true;
#else
    public static readonly bool BuildEnforced = false;
#endif

    /// <summary>
    /// Whether this build can license anything at all (spec §8.12 "Where the License page lives", §9.2 L1): it trusts at
    /// least one license-signing key. Debug builds trust dev-1 and every build from launch step L1 trusts the production
    /// keys; a release build before L1 trusts none, so it could never activate, and a failed activation would wrongly
    /// blame the internet connection. Without a key FS Studio shows no License item, no Options License card and no license
    /// line in the status bar. A build with the switch on always shows them (it can't be packaged without the keys).
    /// </summary>
    public static bool HasLicensing => HasLicensingFor(LicenseTrust.Kids, BuildEnforced);

    /// <summary><see cref="HasLicensing"/> for a trust list and a build switch (tests).</summary>
    internal static bool HasLicensingFor(IReadOnlyCollection<string> trustedKids, bool enforced) => enforced || trustedKids.Count > 0;

    /// <summary>The status bar re-reads the status this often (spec §8.7).</summary>
    public static readonly TimeSpan StatusEvery = TimeSpan.FromMinutes(1);

    /// <summary>The setting that remembers the term warning the user has seen ("yyyy-MM-dd:threshold").</summary>
    internal const string TermSeenSetting = "LicenseTermWarningSeen";

    private readonly LicensingServiceOptions _o;
    private readonly StartupMachineId _machineId;
    private readonly LicenseStore? _store;
    private readonly Entitlements? _entitlements;
    private readonly LicensingClient? _client;
    private readonly CheckInScheduler? _scheduler;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private ITimer? _timer;
    private LicensingStatus? _status;
    private LicenseView _view;
    private bool _started, _sessionLicensed, _shellShown, _deactivatedNow, _disposed;
    private bool _shellOpenOnUi;                          // the window shows the shell: from the start, or once ShellRequested ran
    private readonly List<Action> _shellWaiters = [];     // WhenShellShown work waiting for the shell
    private int _refreshQueued;
    private (Exception Error, DateTimeOffset At, string Where)? _fault;   // the last licensing fault, for Copy details
    private bool _faultActive;                                            // the last license check failed (not just an old one)

    /// <summary>The app's service, made by <see cref="InitializeForApp"/>.</summary>
    public static LicensingService? Current { get; private set; }

    internal LicensingService(LicensingServiceOptions options)
    {
        _o = options ?? throw new ArgumentNullException(nameof(options));
        _machineId = options.MachineId ?? new StartupMachineId(options.Store.ReadOsMachineId);
        _machineId.Found += OnMachineIdFound;
        try
        {
            var storeOptions = options.MachineId is null ? options.Store with { ReadOsMachineId = _machineId.Get } : options.Store;
            _store = new LicenseStore(storeOptions);
            _entitlements = new Entitlements(_store);
            _client = new LicensingClient(_store, options.Client, options.Local);
            _scheduler = new CheckInScheduler(_client, options.Random);
        }
        catch (Exception ex)
        {
            RecordFault(ex, "making the license store");
            _store = null;
            _entitlements = null;
            _client = null;
            _scheduler = null;
        }
        _view = FaultView();
    }

    // a service whose options couldn't even be made (a bug): no store; it opens the shell unless the switch is on and no
    // start within the last 30 days found a valid license (§8.12c)
    private LicensingService(LicensingServiceOptions options, Exception fault)
    {
        _o = options;
        _machineId = new StartupMachineId(() => null);
        RecordFault(fault, "making the license store");
        _view = FaultView();
    }

    /// <summary>
    /// The app's licensing (App.OnLaunched, before the first window): this computer's store and the network settings of
    /// the environment, "studio" in the User-Agent, the UI thread through <paramref name="post"/>. Runs
    /// <see cref="Initialize"/>. Never throws: whatever happens, the result says whether the shell opens.
    /// </summary>
    public static LicensingService InitializeForApp(string version, Action<Action> post)
    {
        LicensingService service;
        try
        {
            var machineId = new StartupMachineId(() => MachineIdentity.OperatingSystemId);
            // the legacy id is m1 (or the host-name id) on Windows and macOS: read through the same reader, so nothing
            // waits on a slow operating-system read (spec §8.4)
            var store = LicenseStoreOptions.ForThisComputer() with
            {
                ReadOsMachineId = machineId.Get,
                ReadLegacyId = () => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? machineId.Get() ?? MachineIdentity.HostNameId
                    : MachineIdentity.HostNameId,
            };
            service = new LicensingService(new LicensingServiceOptions
            {
                Store = store,
                Client = LicensingClientOptions.FromEnvironment(LicensingApp.Studio, version),
                MachineId = machineId,
                Post = post,
                AppVersion = version,
                Settings = SettingsStore.Values,
            });
        }
        catch (Exception ex)
        {
            // nothing here reads the environment or a file, so it can't fail the same way
            service = new LicensingService(new LicensingServiceOptions
            {
                Store = new LicenseStoreOptions(),
                Client = new LicensingClientOptions { Endpoints = LicensingEndpoints.Compiled },
                Post = post,
                AppVersion = version,
            }, ex);
        }
        Current = service;
        try { service.Initialize(); }
        catch (Exception ex)
        {
            // Initialize doesn't throw; if a bug makes it, the start-up rule of §8.12c still decides
            service.RecordFault(ex, "the start-up license check");
            bool open = !service.Enforced || service.RecentlyLicensed();
            lock (service._gate)
            {
                service.StartWithShell = open;
                service._shellShown = open;
                service._shellOpenOnUi = open;
            }
        }
        return service;
    }

    // ---- what the UI reads ----------------------------------------------------------------------------------------------

    /// <summary>What the License page, the nav dot and the status bar show now.</summary>
    public LicenseView View => Volatile.Read(ref _view);

    /// <summary>The start-up decision (§8.12a): the shell, or (only while the build switch is on) the activation screen.</summary>
    public bool StartWithShell { get; private set; } = true;

    /// <summary>Whether the shell is showing (or about to): true from the start, or once <see cref="ShellRequested"/> was raised.</summary>
    public bool ShellShown
    {
        get { lock (_gate) return _shellShown; }
    }

    /// <summary>The build switch this service follows.</summary>
    public bool Enforced => _o.Enforced;

    /// <summary>Raised on the UI thread after the view changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised once on the UI thread when the activation screen should give way to the shell (a successful
    /// activation, load or check; or the machine id read late, §8.4).</summary>
    public event EventHandler? ShellRequested;

    /// <summary>The scheduler (tests step it with their clock).</summary>
    internal CheckInScheduler? Scheduler => _scheduler;
    internal LicenseStore? Store => _store;
    internal LicensingClient? Client => _client;

    private TimeProvider Clock => _o.Store.Clock;

    // ---- start-up (spec §8.12, §8.12a, §8.12c) ----------------------------------------------------------------------------

    /// <summary>The start-up gate: synchronous and local, no network call. Never throws.</summary>
    public void Initialize()
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
        }
        string how;
        bool open = Decide(out how);
        lock (_gate)
        {
            StartWithShell = !_o.Enforced || open;
            _shellShown = StartWithShell;
            _shellOpenOnUi = StartWithShell;
        }
        Volatile.Write(ref _view, BuildViewSafely());
        StartBackground();
        Log($"Licensing: {how}; {(StartWithShell ? "the shell opens" : "the activation screen opens")} ({LicenseTrust.BuildMarker}, enforcement {(_o.Enforced ? "on" : "off")}).");
    }

    // the machine id (at most 2 s), the outbox, then the start-up decision; whether the start found the computer open
    private bool Decide(out string how)
    {
        if (_store is null || _entitlements is null)
        {
            bool recent = RecentlyLicensed();
            how = recent ? "no license store, licensed within 30 days" : "no license store";
            return recent;
        }
        try
        {
            if (!_machineId.WaitAtStart(_o.MachineIdWait))
                Log("Licensing: this computer's ID wasn't read within 2 s; the license is checked with the saved ID until it is.");
            var finished = _store.FinishOutbox(out int count);
            if (!finished.Ok) Log("Licensing: " + finished.Message);
            else if (count > 0) Log($"Licensing: finished {count} deactivation(s) left in the outbox.");
            var decision = _entitlements.DecideAtStart();
            if (decision.Fault is { } fault) RecordFault(fault, "the start-up license check");
            lock (_gate)
            {
                _status = decision.Status;
                _sessionLicensed = decision.Licensed;
            }
            how = decision.Licensed ? "licensed"
                : decision.PassedOnFault ? $"license check failed, licensed at a start at {(decision.LastLicensedUtc is { } at ? LicenseState.TimeText(at) : "?")}"
                : "not licensed";
            return decision.Open;
        }
        catch (Exception ex)
        {
            RecordFault(ex, "the start-up license check");
            bool recent = RecentlyLicensed();
            how = recent ? "license check failed, licensed within 30 days" : "license check failed";
            return recent;
        }
    }

    // a licensing fault with no store or status: open when a start within the last 30 days found a valid license (§8.12c)
    private bool RecentlyLicensed()
    {
        try
        {
            var store = _store;
            if (store is null)
            {
                LicenseStoreOptions options;
                try { options = _o.Store.UserStateDir is null ? LicenseStoreOptions.ForThisComputer() : _o.Store; }
                catch (Exception) { options = _o.Store; }
                store = new LicenseStore(options);
            }
            var last = store.ReadLastLicensedUtcSafely();
            return last is { } t && (Clock.GetUtcNow() - t).Duration() <= Entitlements.FaultGrace;
        }
        catch (Exception) { return false; }
    }

    private void StartBackground()
    {
        try
        {
            if (_store != null) _store.Changed += (_, _) => QueueRefresh();
            if (_scheduler != null)
            {
                _scheduler.Checked += (_, _) => QueueRefresh();
                _scheduler.DeactivationsSent += (_, _) => QueueRefresh();
                _scheduler.Start();
            }
            _timer = Clock.CreateTimer(_ => QueueRefresh(), null, StatusEvery, StatusEvery);
        }
        catch (Exception ex) { RecordFault(ex, "starting the check-ins"); }
    }

    // the operating system's id came after the start-up wait: validate again (spec §8.4); on the activation screen, a
    // license that is now valid opens the shell
    private void OnMachineIdFound()
    {
        try
        {
            _store?.Invalidate();
            if (_store?.FinishOutbox(out _) is { Ok: false } finished) Log("Licensing: " + finished.Message);
            var decision = _entitlements?.DecideAtStart();
            if (decision?.Fault is { } fault) RecordFault(fault, "the license check after reading this computer's ID");
            Log("Licensing: this computer's ID was read; the license was checked again.");
        }
        catch (Exception ex) { RecordFault(ex, "the license check after reading this computer's ID"); }
        QueueRefresh();
    }

    // ---- the view, re-read once a minute and after every change ------------------------------------------------------

    /// <summary>Re-reads the status in the background (coalesced); <see cref="Changed"/> follows when anything shown changed.</summary>
    public void QueueRefresh()
    {
        if (_disposed || Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await _refreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                Volatile.Write(ref _refreshQueued, 0);
                RefreshCore(force: false);
            }
            catch (Exception ex) { RecordFault(ex, "the license check"); }
            finally { _refreshLock.Release(); }
        });
    }

    /// <summary>Re-reads the status now (off the UI thread) and raises <see cref="Changed"/>; the view is current when the
    /// task ends.</summary>
    public Task RefreshAsync() => Task.Run(async () =>
    {
        await _refreshLock.WaitAsync().ConfigureAwait(false);
        try { RefreshCore(force: true); }
        catch (Exception ex) { RecordFault(ex, "the license check"); }
        finally { _refreshLock.Release(); }
    });

    private void RefreshCore(bool force)
    {
        LicensingStatus? status = null;
        try { status = _entitlements?.Status(); }
        catch (Exception ex) { RecordFault(ex, "the license check"); }
        // an outbox deactivation whose own steps here aren't finished (spec §8.9 step 2: its tombstone couldn't be written, or
        // it was saved without its entry), made in this session or by another program, is finished as at the next start,
        // once that works: its license file then goes, and it is sent. Only then: a settled outbox (a copy left that this
        // process may not delete) never makes a re-read take the lock
        if (_store != null)
        {
            try
            {
                if (OutboxUnfinished(_store) && _store.FinishOutbox(out int finished).Ok && finished > 0) status = _entitlements?.Status() ?? status;
            }
            catch (Exception ex) { RecordFault(ex, "finishing a deactivation"); }
        }
        bool openShell = false;
        string before;
        LicenseView view;
        lock (_gate)
        {
            before = _view.Signature;
            if (status != null)
            {
                _status = status;
                _faultActive = false;   // the license was checked again: an earlier fault no longer shows
                if (status.Licensed) _sessionLicensed = true;
            }
        }
        view = BuildViewSafely();
        lock (_gate)
        {
            _view = view;
            if (!_shellShown && status is { Licensed: true })
            {
                _shellShown = true;
                openShell = true;
            }
        }
        if (force || openShell || view.Signature != before) RaiseChanged(openShell);
    }

    // whether an outbox deactivation of this computer isn't finished here, read as a reader (no lock): a pending one whose
    // activation isn't tombstoned, or a document saved without its entry
    private static bool OutboxUnfinished(LicenseStore store)
    {
        var snapshot = store.Snapshot();
        return snapshot.State.PendingDeactivations.Any(d => !snapshot.Tombstones.ContainsKey(d.ActivationId)) ||
               store.UnqueuedDeactivations(snapshot).Count > 0;
    }

    private void RaiseChanged(bool openShell) => _o.Post(() =>
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _o.Log("Licensing: a Changed listener failed", ex); }
        if (!openShell) return;
        try { ShellRequested?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _o.Log("Licensing: opening the shell failed", ex); }
        RunShellWaiters();
    });

    /// <summary>
    /// Runs <paramref name="action"/> once the window shows the shell (spec §8.12a: files opened by double-click wait behind
    /// the activation screen and open then): at once when it already does, else on the UI thread right after
    /// <see cref="ShellRequested"/>'s listeners, so the window has swapped the shell in first. Each action runs once; one
    /// that throws is logged and the others still run. Call it on the UI thread.
    /// </summary>
    public void WhenShellShown(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            if (!_shellOpenOnUi)
            {
                _shellWaiters.Add(action);
                return;
            }
        }
        RunShellWaiter(action);
    }

    private void RunShellWaiters()
    {
        Action[] waiting;
        lock (_gate)
        {
            _shellOpenOnUi = true;
            waiting = [.. _shellWaiters];
            _shellWaiters.Clear();
        }
        foreach (var action in waiting) RunShellWaiter(action);
    }

    private void RunShellWaiter(Action action)
    {
        try { action(); }
        catch (Exception ex) { _o.Log("Licensing: work waiting for the shell failed", ex); }
    }

    private LicenseView BuildViewSafely()
    {
        try { return BuildView(); }
        catch (Exception ex)
        {
            RecordFault(ex, "showing the license");
            return FaultView();
        }
    }

    // the license couldn't be checked at all (§8.12c): the fault sentence with Copy details, nothing else known
    private LicenseView FaultView()
    {
        var status = new LicenseMessage(StartWithShell || !_o.Enforced ? StudioLicenseTexts.Fault : StudioLicenseTexts.FaultNotLicensed,
                                        [LicenseAction.CopyDetails], LicenseMessageKind.Error);
        return new LicenseView(false, false, status, null, null, null, [], [], false, _o.Enforced, StudioLicenseTexts.CheckInLine(CheckRecord.None, _o.Zone),
                               _client?.Options.Endpoints.OffReason, false, null, null);
    }

    private LicenseView BuildView()
    {
        LicensingStatus? status;
        bool sessionLicensed, deactivatedNow, faultActive;
        lock (_gate)
        {
            status = _status;
            sessionLicensed = _sessionLicensed;
            deactivatedNow = _deactivatedNow;
            faultActive = _faultActive;
        }
        if (status is null || _store is null || _client is null) return FaultView();

        var snapshot = _store.Snapshot();
        var state = snapshot.State;
        string os = ClientDocuments.ThisOs;

        // one block per valid license file bound to this computer (two copies of one activation are one block)
        var blocks = new List<LicenseBlockView>();
        foreach (var group in status.Files.Where(f => f.Valid && f.Terms != null)
                                          .GroupBy(f => f.Terms!.ActivationId ?? f.Candidate.Path, StringComparer.Ordinal))
        {
            var terms = group.OrderByDescending(f => f.Candidate.IssuedOrder).First().Terms!;
            var entry = terms.ActivationId is { } id && state.Activations.TryGetValue(id, out var a) ? a : null;
            string m1 = terms.IsV1 ? status.Machine.M1 ?? status.Machine.LegacyId ?? "" : terms.Machines.FirstOrDefault() ?? "";
            // the label as the portal shows it: one the CLI kept as typed (it can't normalize: uncut, not NFC) is cleaned here
            string label = entry is { Label.Length: > 0 } ? ClientDocuments.CleanLabel(entry.Label) : "";
            string computer = label.Length > 0 ? label : StudioLicenseTexts.DefaultComputerName(m1, os);
            blocks.Add(new LicenseBlockView(StudioLicenseTexts.LicenseRow(terms), terms.Licensee, computer, terms.Id, terms.ActivationId,
                                            !terms.IsV1 && terms.ActivationId != null, entry?.Shared == true));
        }

        // the deactivations Film Sense hasn't got: the pending entries, and the documents saved for sending without one (a
        // deactivation whose first save failed and that couldn't be taken back), which the next status re-read finishes, as
        // the next start does, and which are sent after that
        var unqueued = _store.UnqueuedDeactivations(snapshot);
        var pending = state.PendingDeactivations.Concat(unqueued.Select(u => new PendingDeactivation(u.ActivationId, u.LicenseNumber, "", 0, null))).ToList();

        // the status: activated, or the start-up screen's reason (§8.12a) with its buttons. Right after this session
        // deactivated, while that deactivation isn't finished here yet (every valid file left is of a deactivation queued
        // here), the Deactivate result shows as it does once it is finished (§8.12, §8.9 step 2), with no button: activating
        // waits for the queued deactivation
        var queued = new HashSet<string>(pending.Select(d => d.ActivationId), StringComparer.Ordinal);
        var valid = status.Files.Where(f => f.Valid).Select(f => f.Terms?.ActivationId).ToList();
        bool unfinished = deactivatedNow && status.Licensed && valid.Count > 0 && valid.All(id => id != null && queued.Contains(id));
        LicenseMessage statusLine;
        if (unfinished) statusLine = new LicenseMessage(LicensingTexts.Deactivated, []);
        else if (status.Licensed) statusLine = new LicenseMessage(StudioLicenseTexts.Activated, []);
        else
        {
            var reason = status.Reason ?? new NotLicensedReason(null, "", null, null);
            var terms = reason.Path is { } path ? status.Files.FirstOrDefault(f => f.Candidate.Path == path)?.Terms : null;
            bool idChanged = reason.Reason is LicenseFailure.OtherComputer or LicenseFailure.HardwareChanged && SafeFindRetire(snapshot);
            statusLine = StudioLicenseTexts.ForReason(reason, terms, idChanged, deactivatedNow);
        }

        var notice = status.Notice is { } n
            ? new LicenseMessage(n.Message(ComputerNotice.Studio, _o.Zone), [LicenseAction.CheckInNow], LicenseMessageKind.Warning)
            : null;
        var term = status.TermWarning is { } tw
            ? new LicenseMessage(tw.Message, [LicenseAction.ContactFilmSense], LicenseMessageKind.Warning)
            : null;
        bool termSeen = status.TermWarning is { } warning && TermSeen(warning);
        var faultLine = faultActive ? new LicenseMessage(StudioLicenseTexts.Fault, [LicenseAction.CopyDetails], LicenseMessageKind.Error) : null;
        LicenseMessage[] deactivations = status.Machine.M1 is { } m1Here
            ? pending.Select(d => StudioLicenseTexts.ForPendingDeactivation(d, _store.OutboxPath(m1Here, d.ActivationId))).ToArray()
            : [];
        bool unsent = pending.Any(d => !d.Final);

        // the status bar shows only what needs attention, never a failed check (spec §8.12)
        string? bar = notice?.Text ?? (term != null && !termSeen ? term.Text : null) ??
                      (sessionLicensed && !status.Licensed || unfinished ? statusLine.Text : null);

        return new LicenseView(
            Known: true,
            Licensed: status.Licensed,
            Status: statusLine,
            Notice: notice,
            Term: term,
            Fault: faultLine,
            Deactivations: deactivations,
            Licenses: blocks.ToArray(),
            NeedsActivation: !status.Licensed,
            Enforced: _o.Enforced,
            CheckInLine: StudioLicenseTexts.CheckInLine(state.Check, _o.Zone),
            ChecksOff: _client.Options.Endpoints.OffReason,
            Attention: notice != null || (term != null && !termSeen) || unsent,
            StatusBarText: bar,
            TermWarning: status.TermWarning);
    }

    private bool SafeFindRetire(StoreSnapshot snapshot)
    {
        try { return _client?.Files.FindRetire(snapshot) != null; }
        catch (Exception) { return false; }
    }

    // ---- the term warning the user has seen (spec §8.12: raised at 30, 14 and 7 days) ------------------------------------

    private bool TermSeen(TermWarning warning)
    {
        try
        {
            if (_o.Settings is not { } settings || !settings.TryGetValue(TermSeenSetting, out var value) || value is not string text) return false;
            int colon = text.IndexOf(':');
            return colon > 0 && text[..colon] == warning.LastDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) &&
                   int.TryParse(text[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seen) && seen <= warning.Threshold;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The License page was shown: the term warning on it now counts as seen, so the status bar and the nav dot
    /// let it rest until its next step (14, then 7 days left).</summary>
    public void TermWarningSeen()
    {
        if (View.TermWarning is not { } warning || TermSeen(warning) || _o.Settings is not { } settings) return;
        try { settings[TermSeenSetting] = $"{warning.LastDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}:{warning.Threshold.ToString(CultureInfo.InvariantCulture)}"; }
        catch (Exception) { return; }
        QueueRefresh();
    }

    // ---- actions (spec §8.8, §8.9) ------------------------------------------------------------------------------------

    /// <summary>Activates this computer with a license key (spec §8.9): the sentence and buttons of §8.12, and whether the
    /// no-internet steps open by themselves.</summary>
    public async Task<LicenseActionOutcome> ActivateAsync(string licenseKey, string? label, CancellationToken cancel = default)
    {
        if (_client is null) return FaultOutcome();
        ActivationResult result;
        try { result = await Task.Run(() => _client.ActivateAsync(licenseKey, label, cancel), cancel).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return await FailedAsync(ex, "activating").ConfigureAwait(false); }
        if (result.Ok)
        {
            lock (_gate) _deactivatedNow = false;
            Log($"Licensing: activated (license file {result.Path}{(result.Reused ? ", shared computer" : "")}).");
        }
        else Log($"Licensing: activation refused ({result.Failure}{(result.Code is { } code ? " " + code : "")}{(result.Network is { } net ? ", " + net.What : "")}).");
        await RefreshAsync().ConfigureAwait(false);
        return StudioLicenseTexts.ForActivation(result);
    }

    /// <summary>Check in now (spec §8.8): every pending deactivation is sent, then one check of every license file of this
    /// computer, each waiting up to 30 s.</summary>
    public async Task<LicenseActionOutcome> CheckInNowAsync(CancellationToken cancel = default)
    {
        if (_client is null || _store is null) return FaultOutcome();
        CheckInOutcome outcome;
        try
        {
            outcome = await Task.Run(async () =>
            {
                await _client.SendPendingDeactivationsAsync(interactive: true, cancel).ConfigureAwait(false);
                return await _client.CheckInAsync(interactive: true, cancel).ConfigureAwait(false);
            }, cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return await FailedAsync(ex, "checking in").ConfigureAwait(false); }
        await RefreshAsync().ConfigureAwait(false);
        CheckRecord record;
        try { record = _store.Machine().M1 is { } m1 ? _store.ReadState(m1).Check : CheckRecord.None; }
        catch (Exception ex)
        {
            RecordFault(ex, "reading the check record");
            record = CheckRecord.None;
        }
        return StudioLicenseTexts.ForCheckIn(outcome, record, _o.Zone);
    }

    /// <summary>Deactivates this computer's license <paramref name="licenseNumber"/> (spec §8.9): the outbox first, then the
    /// post. FS Studio keeps running; the next start decides (§8.12b).</summary>
    public async Task<LicenseActionOutcome> DeactivateAsync(string? licenseNumber, CancellationToken cancel = default)
    {
        if (_client is null) return FaultOutcome();
        DeactivationResult result;
        try { result = await Task.Run(() => _client.DeactivateAsync(licenseNumber, cancel), cancel).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return await FailedAsync(ex, "deactivating").ConfigureAwait(false); }
        if (result.Deactivated)
        {
            lock (_gate) _deactivatedNow = true;
            Log($"Licensing: deactivated {result.LicenseNumber} ({result.Outcome}).");
        }
        await RefreshAsync().ConfigureAwait(false);
        return StudioLicenseTexts.ForDeactivation(result);
    }

    /// <summary>Save request file (spec §8.9): no network call.</summary>
    public async Task<LicenseActionOutcome> SaveRequestFileAsync(string path, string? label)
    {
        if (_client is null) return FaultOutcome();
        RequestFileResult result;
        try { result = await Task.Run(() => _client.Files.WriteRequest(path, label)).ConfigureAwait(false); }
        catch (Exception ex) { return await FailedAsync(ex, "saving a request file").ConfigureAwait(false); }
        if (!result.Ok) return new(false, new(result.Message ?? FileLock.BusyMessage, [], LicenseMessageKind.Error));
        Log($"Licensing: saved the request file {result.Path}.");
        return new(true, new(StudioLicenseTexts.SavedRequest(result.Path!), []));
    }

    /// <summary>Load license file (spec §8.9), for this user or, with <paramref name="machineWide"/>, for all users (needs
    /// administrator). No network call.</summary>
    public async Task<LicenseActionOutcome> LoadLicenseFileAsync(string path, bool machineWide)
    {
        if (_client is null) return FaultOutcome();
        ImportResult result;
        try { result = await Task.Run(() => _client.Files.Import(path, machineWide)).ConfigureAwait(false); }
        catch (Exception ex) { return await FailedAsync(ex, "loading a license file").ConfigureAwait(false); }
        if (result.Note is { } note) Log("Licensing: " + note);
        await RefreshAsync().ConfigureAwait(false);
        if (!result.Ok) return new(false, new(result.Message ?? FileLock.BusyMessage, [], LicenseMessageKind.Error));
        if (!result.Installed) return new(false, new(result.Message ?? StudioLicenseTexts.Activated, []));   // a newer file is already installed
        Log($"Licensing: loaded the license file {result.Path}{(machineWide ? " for all users" : "")}.");
        if (result.Validity is { } refusal) return new(false, new(refusal.Message, [], LicenseMessageKind.Error));
        lock (_gate) _deactivatedNow = false;
        return new(true, new(StudioLicenseTexts.Activated, []));
    }

    /// <summary>Save deactivation file (spec §8.9 steps 5–6): deactivates here first when it hasn't been, then saves the
    /// outbox document to <paramref name="path"/>. No network call.</summary>
    public async Task<LicenseActionOutcome> SaveDeactivationFileAsync(string? licenseNumber, string path)
    {
        if (_client is null) return FaultOutcome();
        DeactivationFileResult result;
        try { result = await Task.Run(() => _client.Files.WriteDeactivationFile(licenseNumber, path)).ConfigureAwait(false); }
        catch (Exception ex) { return await FailedAsync(ex, "saving a deactivation file").ConfigureAwait(false); }
        if (result.Deactivated) lock (_gate) _deactivatedNow = true;
        await RefreshAsync().ConfigureAwait(false);
        if (!result.Ok) return new(false, new(result.Message ?? FileLock.BusyMessage, [], LicenseMessageKind.Error));
        Log($"Licensing: saved the deactivation file {result.Path}.");
        return new(true, new(StudioLicenseTexts.SavedDeactivation(result.Path!), []));
    }

    /// <summary>Whether this computer's activation of <paramref name="licenseNumber"/> is shared by several users (the
    /// Deactivate dialog then says so, spec §8.9 R25).</summary>
    public bool IsShared(string licenseNumber) => View.Licenses.Any(b => b.LicenseNumber == licenseNumber && b.Shared);

    /// <summary>A sensible request-file label: the current activation's computer name, if any.</summary>
    public string? CurrentLabel()
    {
        try
        {
            if (_store?.Machine().M1 is not { } m1) return null;
            var state = _store.ReadState(m1);
            return View.Licenses.Select(b => b.ActivationId).Where(id => id != null)
                       .Select(id => state.Activations.TryGetValue(id!, out var a) ? a.Label : null)
                       .FirstOrDefault(l => !string.IsNullOrEmpty(l));
        }
        catch (Exception) { return null; }
    }

    private LicenseActionOutcome FaultOutcome() => new(false, new(StudioLicenseTexts.Fault, [LicenseAction.CopyDetails], LicenseMessageKind.Error));

    private async Task<LicenseActionOutcome> FailedAsync(Exception ex, string what)
    {
        RecordFault(ex, what);
        await RefreshAsync().ConfigureAwait(false);
        return FaultOutcome();
    }

    // ---- licensing faults (spec §8.12c) -------------------------------------------------------------------------------

    private void RecordFault(Exception ex, string where)
    {
        DateTimeOffset at;
        try { at = Clock.GetUtcNow(); }
        catch (Exception) { at = DateTimeOffset.UtcNow; }
        lock (_gate)
        {
            _fault = (ex, at, where);
            _faultActive = true;
        }
        try { _o.Log($"Licensing fault in {where} (FS Studio keeps working)", ex); }
        catch (Exception) { /* logging never throws */ }
    }

    /// <summary>The last licensing fault, for tests.</summary>
    internal Exception? LastFault
    {
        get { lock (_gate) return _fault?.Error; }
    }

    private void Log(string message)
    {
        try { _o.Log(message, null); }
        catch (Exception) { /* logging never throws */ }
    }

    // ---- Copy details (spec §8.12) --------------------------------------------------------------------------------------

    /// <summary>
    /// The text Copy details puts on the clipboard, for Film Sense support: the app and version, the build marker, the
    /// OS, m1 and its source (os, saved or fallback), h1, the store root, each license file with its path and reason, the
    /// check record, notices and marks, the clock skew, pending deactivations and the last licensing fault. It never holds
    /// a license key or a deactivation key.
    /// </summary>
    public string DetailsText()
    {
        var sb = new StringBuilder();
        void Line(string text) => sb.Append(text).Append('\n');
        string Time(DateTimeOffset? t) => t is { } v ? LicenseState.TimeText(v) : "none";
        try
        {
            Line($"FS Studio {_o.AppVersion} (licensing: {LicenseTrust.BuildMarker}, enforcement {(_o.Enforced ? "on" : "off")}, {(StartWithShell ? "opened the shell" : "opened the activation screen")})");
            Line($"OS: {RuntimeInformation.OSDescription} ({ClientDocuments.ThisOs}, {RuntimeInformation.OSArchitecture})");
            Line($"Now: {Time(Clock.GetUtcNow())}; time zone {_o.Zone.Id}");
            if (_store is null || _client is null)
            {
                Line("License store: none (it couldn't be made)");
            }
            else
            {
                var snapshot = _store.Snapshot();
                var machine = snapshot.Machine;
                var state = snapshot.State;
                Line($"Machine ID (m1): {machine.M1 ?? "none"} (source: {machine.Source}); hardware ID (h1): {machine.H1 ?? "none"}; host: {machine.Host ?? "unknown"}");
                if (machine.LegacyId is { } legacy && legacy != machine.M1) Line($"Legacy ID: {legacy}");
                Line($"Store root: {_store.Options.UserRoot ?? "none"} (licenses: {_store.UserLicensesDir ?? "none"}; state: {_store.UserStateDir ?? "none"})");
                if (_store.UserRootProblem is { } rootProblem) Line("Store problem: " + rootProblem);
                Line($"For all users: {_store.Options.MachineLicensesDir ?? "none"}");
                Line($"Server: {_client.Options.Endpoints.Server ?? "none"}{(_client.Options.Endpoints.OffReason is { } off ? " (" + off + ")" : "")}");
                if (_client.Options.SettingProblem is { } setting) Line("Setting problem: " + setting);

                var status = _status;
                Line(status is null ? "Status: unknown" : $"Status: {(status.Licensed ? "licensed" : "not licensed")}{(status.Reason is { } r ? " (" + (r.Reason?.ToString() ?? "no file") + ": " + r.Message + ")" : "")}");
                Line("License files:");
                if (status is null || status.Files.Count == 0) Line("   none");
                else
                    foreach (var f in status.Files)
                    {
                        string what = f.Terms is { } t
                            ? $"{t.Id}{(t.ActivationId is { } id ? ", activation " + id : "")}, expires {(t.Expires is { } e && e != DateOnly.MaxValue ? e.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "never")}{(t.Trial ? ", trial" : "")}, issued {Time(t.IssuedAt)}"
                            : "not readable";
                        Line($"   {f.Candidate.Path} [{f.Candidate.Location}]: {what}: {(f.Valid ? "valid" : f.Refusal?.Message)}{(f.Refusal?.Details is { } d ? " (" + d + ")" : "")}");
                    }
                foreach (string problem in snapshot.Problems) Line("Problem: " + problem);

                var check = state.Check;
                Line("Check-in: " + CheckInReport.Line(check, _o.Zone));
                Line($"   last success {Time(check.LastSuccessUtc)}, last attempt {Time(check.LastAttemptUtc)}, host {check.Host ?? "none"}, error {check.Error ?? "none"}");
                if (_scheduler != null)
                    Line($"   next check {Time(_scheduler.NextCheckUtc == DateTimeOffset.MaxValue ? null : (DateTimeOffset?)_scheduler.NextCheckUtc)}{(_scheduler.LastFault is { } sf ? "; scheduler fault " + sf.GetType().Name + ": " + sf.Message : "")}");
                foreach (var (id, a) in state.Activations)
                {
                    if (a.Notice is null && a.Mark == LicenseMark.None && !a.Shared) continue;
                    var parts = new List<string>();
                    if (a.Notice is { } n) parts.Add($"notice {n.Status} since {Time(n.SinceUtc)}, stops after {Time(n.StopsAfterUtc)}");
                    if (a.Mark != LicenseMark.None) parts.Add($"marked {CheckInStatus.NameOf(a.Mark)}");
                    if (a.Shared) parts.Add("shared computer");
                    Line($"Activation {id}: {string.Join("; ", parts)}");
                }
                if (status?.Notice is { } notice) Line("Notice: " + notice.Message(ComputerNotice.Studio, _o.Zone));
                if (status?.TermWarning is { } term) Line("Term: " + term.Message);
                Line(state.ClockSkew is { } skew
                    ? $"Clock skew: {skew.Seconds.ToString("+#;-#;0", CultureInfo.InvariantCulture)} s (local − server), measured {Time(skew.MeasuredUtc)}"
                    : "Clock skew: not measured");
                if (state.LastStop is { } stop) Line($"Last stop: {stop.Status} {stop.LicenseNumber} at {Time(stop.AtUtc)}");
                Line($"Last licensed start: {Time(state.LastLicensedUtc)}");
                if (state.SavedMachineId is { } saved) Line($"Saved machine ID: {saved.M1} (host {saved.Host}, h1 {saved.H1 ?? "none"})");
                var unqueued = _store.UnqueuedDeactivations(snapshot);
                if (state.PendingDeactivations.Count == 0 && unqueued.Count == 0) Line("Pending deactivations: none");
                foreach (var d in state.PendingDeactivations)
                    Line($"Pending deactivation: {d.LicenseNumber} (activation {d.ActivationId}), {d.Attempts} attempt(s), {(d.Final ? "refused for good" : "still sent")}, last error {d.LastError ?? "none"}, file {(machine.M1 is { } m1 ? _store.OutboxPath(m1, d.ActivationId) : null) ?? "none"}");
                foreach (var (id, number, file) in unqueued)
                    Line($"Pending deactivation: {(number.Length > 0 ? number : "unknown license")} (activation {id}), saved without its entry (the next start finishes it), file {file}");
                if (state.PendingRequests.Count > 0) Line($"Request files waiting for their license file: {state.PendingRequests.Count}");
                if (state.PendingActivation is { } pa) Line($"Activation in flight since {Time(pa.Created)}");
            }
        }
        catch (Exception ex) { Line($"(Copy details stopped: {ex.GetType().Name}: {ex.Message})"); }
        var fault = _fault;
        Line(fault is { } f2 ? $"Last licensing fault: {Time(f2.At)} in {f2.Where}: {f2.Error}" : "Last licensing fault: none");
        return sb.ToString();
    }

    // ---- shutting down ----------------------------------------------------------------------------------------------------

    /// <summary>App exit: the scheduler stops; a check in flight gets at most 2 s.</summary>
    public void Shutdown(TimeSpan? grace = null)
    {
        _disposed = true;
        try { _timer?.Dispose(); }
        catch (Exception) { /* stopped */ }
        try { _scheduler?.Shutdown(grace); }
        catch (Exception) { /* stopped */ }
    }

    public void Dispose()
    {
        Shutdown(TimeSpan.Zero);
        try { _client?.Dispose(); }
        catch (Exception) { /* gone */ }
    }
}
