using System.Diagnostics;

namespace FilmSense.Licensing;

/// <summary>What a process of the SDK, the CLI or the native library decided about its license (licensing spec §8.12b–c):
/// <see cref="Open"/> when a valid license was found (<see cref="InUse"/>) or put in use, or when the license check failed
/// with an unexpected exception (a bug, not a refusal) on a computer licensed at a start within the last 30 days
/// (<see cref="PassedOnFault"/>; <see cref="InUse"/> is null then).</summary>
internal sealed record ProcessDecision(bool Open, bool PassedOnFault, LicenseCandidate? InUse, Exception? Fault)
{
    public static readonly ProcessDecision None = new(false, false, null, null);
}

/// <summary>
/// The licensing of one process of the SDK, the CLI or the native library (licensing spec §8.1, §8.8, §8.9, §8.12b–c): one
/// license store, its entitlements and one licensing client ("sdk" in the User-Agent), shared by the SDK's License API and
/// its Guard, the `filmsense license` commands and the native library's exports, so they all see the same files, the same
/// in-process caches and the same decision.
/// <list type="bullet">
/// <item><see cref="Decide"/>: the process decides once (§8.12b). After a valid license is found, or one is put in use
/// (<see cref="Use"/>), it stays decided for the life of the process: a license that stops being valid meanwhile (an
/// applied stop, its end, a deactivation made here) never interrupts it. While none is found it searches again at most
/// once a minute, and at once after <see cref="SearchAgainNow"/> (an install or an activation). A licensing fault passes
/// on a computer licensed within the last 30 days (§8.12c, <see cref="Entitlements.DecideAtStart"/>), which also records
/// lastLicensedUtc at most once an hour.</item>
/// <item><see cref="StartBackground"/>: the first licensing call of a process starts the background work (§8.8, §8.9 step
/// 8): pending deactivations are sent, and a check runs when the last success is 24 h old and the last attempt 1 h old.
/// Nothing waits for it; process exit (or <see cref="Shutdown"/>, fs_shutdown) waits at most 2 s for it.</item>
/// <item>Start-up (§8.9 step 7): before the first decision and before the background work, whichever comes first, the
/// outbox is settled once per process (<see cref="LicenseStore.FinishOutbox"/>), as FS Studio does at its start: a
/// deactivation that stopped after its first step (the process was killed, or its tombstone couldn't be written) is
/// finished before any license file counts, best effort and never throwing.</item>
/// </list>
/// This is licensing code at the programs' edges: no engine code (fitting, AI, the instrument link) calls it.
/// </summary>
internal sealed class LicensingProcess : IDisposable
{
    /// <summary>While no license is found, the process searches again after this long (spec §8.12b).</summary>
    public static readonly TimeSpan SearchAgainAfter = TimeSpan.FromSeconds(60);

    private static readonly object CreateGate = new();
    private static LicensingProcess? _process;
    private static LicensingProcess? _test;

    private readonly object _gate = new();
    private readonly bool _hookProcessExit;
    private readonly CancellationTokenSource _stop = new();
    private ProcessDecision? _decision;
    private long? _failedAt;      // a Clock timestamp (monotonic): the last search that found no license
    private bool _searchNow;
    private int _backgroundStarted, _exitHooked;
    private Task _pendingSend = Task.CompletedTask;
    private long? _pendingSentAt;
    private readonly object _outboxGate = new();
    private volatile bool _outboxSettled;
    private int _settlingThread;            // the managed thread settling the outbox (0: none): its changes are raised after
    private bool _changedWhileSettling;     // the gate is let go, so a listener that waits on another thread's call can't deadlock

    /// <summary>Raised after any process instance's store changed a file (an install, a removal, an applied check-in
    /// answer, a notice change, a deactivation): the SDK's License.Changed.</summary>
    public static event EventHandler? Changed;

    public LicensingProcess(LicenseStore store, LicensingClientOptions options, LocalChecks? local = null, bool hookProcessExit = false)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Entitlements = new Entitlements(store);
        Client = new LicensingClient(store, options ?? throw new ArgumentNullException(nameof(options)), local);
        Background = new BackgroundChecks(Client);
        _hookProcessExit = hookProcessExit;
        store.Changed += (_, _) =>
        {
            if (Volatile.Read(ref _settlingThread) == Environment.CurrentManagedThreadId)
            {
                _changedWhileSettling = true;   // raised once the outbox is settled and its gate let go
                return;
            }
            RaiseChanged();
        };
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* a listener's fault isn't licensing's */ }
    }

    /// <summary>
    /// The process's licensing: made on first use from this computer's store (FILMSENSE_HOME or the user's folders, the
    /// machine-wide and legacy files) and the network settings of the environment, with <paramref name="version"/> (the
    /// SDK's) in the User-Agent; or the instance a test put in place (<see cref="UseForTesting"/>). Making it reads nothing.
    /// </summary>
    public static LicensingProcess Get(string version)
    {
        if (Volatile.Read(ref _test) is { } test) return test;
        if (Volatile.Read(ref _process) is { } made) return made;
        lock (CreateGate)
        {
            if (_process is null)
                Volatile.Write(ref _process, new LicensingProcess(LicenseStore.ForThisComputer(),
                    LicensingClientOptions.FromEnvironment(LicensingApp.Sdk, version), hookProcessExit: true));
            return _process!;
        }
    }

    /// <summary>The instance in use, when one was made (fs_shutdown has nothing to stop otherwise).</summary>
    public static LicensingProcess? Existing => Volatile.Read(ref _test) ?? Volatile.Read(ref _process);

    /// <summary>Uses <paramref name="process"/> (a test's: its own store, client and clock) instead of this computer's until
    /// the returned scope is disposed. Product code never calls this.</summary>
    internal static IDisposable UseForTesting(LicensingProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        var previous = Interlocked.Exchange(ref _test, process);
        return new Restore(() => Volatile.Write(ref _test, previous));
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) restore();
        }
    }

    public LicenseStore Store { get; }
    public Entitlements Entitlements { get; }
    public LicensingClient Client { get; }
    public RequestFiles Files => Client.Files;
    public BackgroundChecks Background { get; }
    public TimeProvider Clock => Store.Options.Clock;

    /// <summary>Where license files are looked for, in order (spec §8.1 SearchLocations): this user's license folder, the
    /// folder for all users of this computer, then the legacy places (both license.fslic paths, the program folder, the
    /// native library's folder). FILMSENSE_LICENSE, when set, is read before the legacy places.</summary>
    public IReadOnlyList<string> SearchLocations
    {
        get
        {
            var list = new List<string>();
            if ((Store.UserLicensesDir ?? Store.Options.UserLicensesDir) is { Length: > 0 } user) list.Add(user);
            if (Store.Options.MachineLicensesDir is { Length: > 0 } machine) list.Add(machine);
            list.AddRange(Store.Options.LegacyFiles);
            return list.Distinct(LicenseStore.PathComparer).ToList();
        }
    }

    // ---- the decision (spec §8.12b–c) -------------------------------------------------------------------------------------

    /// <summary>
    /// The process's decision: once open, kept for the life of the process; otherwise a search (§8.12a–c, through
    /// <see cref="Entitlements.DecideAtStart"/>) at most once a minute, or at once after <see cref="SearchAgainNow"/>. The
    /// license in use is the first valid file in search order. Never throws.
    /// </summary>
    public ProcessDecision Decide()
    {
        if (Volatile.Read(ref _decision) is { Open: true } open) return open;
        SettleOutboxOnce();
        lock (_gate)
        {
            if (_decision is { Open: true } decided) return decided;
            if (!_searchNow && _failedAt is { } at && Clock.GetElapsedTime(at) < SearchAgainAfter) return _decision ?? ProcessDecision.None;
            _searchNow = false;
            StartDecision start;
            try { start = Entitlements.DecideAtStart(); }
            catch (Exception ex) { start = new StartDecision(false, false, false, ex, null, null); }   // DecideAtStart doesn't throw; a clock might
            ProcessDecision decision;
            if (start.Open)
            {
                decision = new ProcessDecision(true, start.PassedOnFault, start.Status?.Files.FirstOrDefault(f => f.Valid)?.Candidate, start.Fault);
                _failedAt = null;
            }
            else
            {
                decision = new ProcessDecision(false, false, null, start.Fault);
                try { _failedAt = Clock.GetTimestamp(); }
                catch (Exception) { _failedAt = null; }
            }
            Volatile.Write(ref _decision, decision);
            return decision;
        }
    }

    /// <summary>Whether this process may use the SDK: <see cref="Decide"/> is open.</summary>
    public bool Licensed => Decide().Open;

    /// <summary>Puts <paramref name="candidate"/> in use for this process (the SDK's License.Use, `filmsense license
    /// &lt;file&gt;`, fs_use_license): the caller has checked it with all of §8.3. It isn't installed.</summary>
    public void Use(LicenseCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (_gate)
        {
            Volatile.Write(ref _decision, new ProcessDecision(true, false, candidate, null));
            _failedAt = null;
        }
    }

    /// <summary>The next <see cref="Decide"/> searches at once (after an install or an activation, spec §8.12b).</summary>
    public void SearchAgainNow()
    {
        lock (_gate) _searchNow = true;
    }

    // ---- background work (spec §8.8, §8.9 step 8) -------------------------------------------------------------------------

    /// <summary>The first call of a process starts the background work (pending deactivations, then a due check) and
    /// returns at once; later calls do nothing. Process exit then waits at most 2 s for it (product instances only).</summary>
    public void StartBackground()
    {
        if (Volatile.Read(ref _backgroundStarted) != 0 || Interlocked.Exchange(ref _backgroundStarted, 1) != 0) return;
        SettleOutboxOnce();   // before the pending deactivations it adds are sent
        try
        {
            lock (_gate) _pendingSentAt = Clock.GetTimestamp();
        }
        catch (Exception) { /* a clock that throws: the gap below starts later */ }
        Background.EnsureStarted(hookProcessExit: false);
        if (_hookProcessExit && Interlocked.Exchange(ref _exitHooked, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
    }

    /// <summary>Spec §8.9 step 7 for this process: the outbox settled once, before the first decision and the background
    /// work, and before a `filmsense license` command reads the store (a caller that comes while another thread settles it
    /// waits for it); best effort, never throwing. FinishOutbox takes the writer lock only when a document may need it. A
    /// change it makes raises <see cref="Changed"/> after the settling is over, outside its gate.</summary>
    internal void SettleOutboxOnce()
    {
        if (_outboxSettled) return;
        bool changed;
        lock (_outboxGate)
        {
            if (_outboxSettled) return;
            Volatile.Write(ref _settlingThread, Environment.CurrentManagedThreadId);
            try { Store.FinishOutbox(out _); }
            catch (Exception) { /* settled at the next start */ }
            finally { Volatile.Write(ref _settlingThread, 0); }
            changed = _changedWhileSettling;
            _changedWhileSettling = false;
            _outboxSettled = true;
        }
        if (changed) RaiseChanged();
    }

    /// <summary>Sends pending deactivations in the background (each fs_license_* export, spec §8.9 step 8): nothing when
    /// network calls are off, while a send or the first background work is in flight, or within 60 s of the last send of
    /// this process. Returns at once.</summary>
    public void SendPendingSoon()
    {
        if (Client.Options.Endpoints.Off || _stop.IsCancellationRequested) return;
        lock (_gate)
        {
            if (!_pendingSend.IsCompleted || !Background.Work.IsCompleted) return;
            try
            {
                if (_pendingSentAt is { } at && Clock.GetElapsedTime(at) < LicenseStore.AttemptGap) return;
                _pendingSentAt = Clock.GetTimestamp();
            }
            catch (Exception) { return; }
            _pendingSend = Task.Run(async () =>
            {
                try
                {
                    if (Store.Machine().M1 is { } m1 && Store.ReadState(m1).PendingDeactivations.Any(d => !d.Final))
                        await Client.SendPendingDeactivationsAsync(interactive: false, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception) { /* background code never throws */ }
            });
        }
    }

    /// <summary>
    /// "Check in now" for the SDK, the CLI and the native library (spec §8.8, §8.9 step 8): every pending deactivation is
    /// sent, then one check of every license file of this computer, each waiting up to 30 s. Never throws for network or
    /// file problems.
    /// </summary>
    public async Task<(CheckInOutcome Check, PendingSendResult Deactivations)> CheckInNowAsync(CancellationToken cancel = default)
    {
        var sent = await Client.SendPendingDeactivationsAsync(interactive: true, cancel).ConfigureAwait(false);
        var outcome = await Client.CheckInAsync(interactive: true, cancel).ConfigureAwait(false);
        return (outcome, sent);
    }

    /// <summary>fs_shutdown and process exit: no new background work starts, and the work in flight gets at most
    /// <paramref name="grace"/> (2 s) in all to finish before it is cancelled. Returns whether nothing was left running.</summary>
    public bool Shutdown(TimeSpan? grace = null)
    {
        var limit = grace ?? CheckInTiming.ExitGrace;
        var watch = Stopwatch.StartNew();
        bool background = Background.WaitForExit(limit);
        Task pending;
        lock (_gate) pending = _pendingSend;
        var left = limit - watch.Elapsed;
        bool sends;
        try { sends = pending.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero); }
        catch (Exception) { sends = true; }
        _stop.Cancel();
        return background && sends;
    }

    public void Dispose()
    {
        Shutdown(TimeSpan.Zero);
        Client.Dispose();
    }
}
