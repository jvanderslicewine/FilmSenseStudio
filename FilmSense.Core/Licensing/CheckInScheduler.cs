using System.Globalization;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>The check timing of licensing spec §8.8, compiled in: no server answer, setting or file changes it (§8.1).</summary>
internal static class CheckInTiming
{
    /// <summary>FS Studio's first check after a start (skipped when a check succeeded within <see cref="RecentSuccess"/>).</summary>
    public static readonly TimeSpan StudioFirstCheck = TimeSpan.FromSeconds(5);
    /// <summary>How often the scheduler looks at the wall clock, so a check due during sleep runs within a minute (R7).</summary>
    public static readonly TimeSpan Look = TimeSpan.FromSeconds(60);
    /// <summary>The time between successful checks, ± <see cref="IntervalJitter"/>.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public const double IntervalJitter = 0.10;
    public static readonly TimeSpan RecentSuccess = TimeSpan.FromHours(1);
    /// <summary>After the 1st, 2nd, 3rd and every later failed attempt, ± <see cref="BackoffJitter"/>; a success resets it.</summary>
    public static readonly IReadOnlyList<TimeSpan> Backoff = [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(24)];
    public const double BackoffJitter = 0.20;
    /// <summary>The SDK, the CLI and the native library check in the background at a process's first licensing call when
    /// the last success is at least this old…</summary>
    public static readonly TimeSpan BackgroundSuccessAge = TimeSpan.FromHours(24);
    /// <summary>…and the last attempt at least this old.</summary>
    public static readonly TimeSpan BackgroundAttemptAge = TimeSpan.FromHours(1);
    /// <summary>Process exit (or fs_shutdown) waits at most this long for a check in flight.</summary>
    public static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);

    /// <summary>The wait after <paramref name="failures"/> failed attempts in a row (1 or more).</summary>
    public static TimeSpan AfterFailure(int failures) => Backoff[Math.Clamp(failures - 1, 0, Backoff.Count - 1)];

    /// <summary><paramref name="span"/> ± <paramref name="fraction"/>, uniformly.</summary>
    public static TimeSpan Jittered(TimeSpan span, double fraction, Random random) =>
        TimeSpan.FromTicks((long)(span.Ticks * (1 + fraction * (2 * random.NextDouble() - 1))));

    /// <summary>Whether a stored time is at least <paramref name="age"/> old: none counts as never, and a time in the future
    /// (the clock was set back) as long ago, so setting the clock back never stalls checks.</summary>
    public static bool AtLeast(DateTimeOffset? stored, TimeSpan age, DateTimeOffset now) => stored is not { } t || t > now || now - t >= age;
}

/// <summary>
/// FS Studio's check-in scheduler (licensing spec §8.8 "When checks run"): the first check 5 s after every start, unless a
/// check of this computer succeeded within the last hour; then every 24 h (± 10 %) after the last success, while it runs.
/// After a failed attempt the next is due after 15 min, then 1 h, then 4 h, then every 24 h, each ± 20 %; a success resets
/// this. Pending deactivations are sent at the first moment and then on the same backoff, whether or not a check is due,
/// and the loop keeps running while any are pending.
/// <list type="bullet">
/// <item>Due times are wall-clock: the scheduler looks every 60 s with <see cref="TimeProvider.GetUtcNow"/>, so after sleep a
/// due check runs within a minute. A check is also due when its wait has passed on the monotonic clock, and a stored time
/// in the future counts as long ago, so setting the clock back never stalls checks.</item>
/// <item>The check record in state/{m1}/ is shared with this user's other processes: a success there (the CLI, "Check in
/// now") moves the next check to 24 h after it, and no attempt starts within 60 s of another (the client writes
/// lastAttemptUtc before each attempt).</item>
/// <item>Nothing waits on it: <see cref="Start"/> returns at once, and a look that finds nothing due does no I/O beyond
/// one look at the state file's size and time. Background code never throws; a fault is kept in
/// <see cref="LastFault"/>.</item>
/// </list>
/// </summary>
internal sealed class CheckInScheduler : IDisposable
{
    private readonly LicensingClient _client;
    private readonly Random _random;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private ITimer? _timer;
    private Task _current = Task.CompletedTask;
    private int _busy;
    private bool _started;   // the first look has run

    // the next check: due when the wall clock reaches _due, or when _wait has passed on the monotonic clock since _since
    private DateTimeOffset _due;
    private long _since;
    private TimeSpan _wait;
    private int _failures;
    private DateTimeOffset? _seenSuccess;

    // the pending deactivations: all of them at the first moment, then on the backoff
    private bool _deactivationsNow = true;
    private DateTimeOffset _deactivationsDue = DateTimeOffset.MaxValue;
    private long _deactivationsSince;
    private TimeSpan _deactivationsWait = TimeSpan.MaxValue;
    private int _deactivationFailures;
    private int _seenPending;

    // the state file as last read
    private (string Path, long Length, DateTime Written)? _stamp;
    private CheckRecord _record = CheckRecord.None;
    private int _pending;

    public CheckInScheduler(LicensingClient client, Random? random = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _random = random ?? Random.Shared;
    }

    private TimeProvider Clock => _client.Clock;

    /// <summary>Raised after each background check run (the License page refreshes; tests watch it).</summary>
    public event EventHandler<CheckInOutcome>? Checked;
    /// <summary>Raised after each send of the pending deactivations.</summary>
    public event EventHandler<PendingSendResult>? DeactivationsSent;

    /// <summary>The last unexpected exception in the scheduler's own work (a bug), for Copy details; null when none.</summary>
    public Exception? LastFault { get; private set; }

    /// <summary>When the next check is due (wall clock), for Copy details and tests.</summary>
    public DateTimeOffset NextCheckUtc
    {
        get { lock (_gate) return _due; }
    }

    /// <summary>Background check runs started (tests).</summary>
    public int Runs { get; private set; }

    /// <summary>The run in flight, or a completed task (tests wait on it).</summary>
    internal Task Current => Volatile.Read(ref _current);

    /// <summary>Starts the loop: the first look 5 s from now, then every 60 s. Returns at once and reads nothing (FS Studio
    /// calls it on its UI thread, where even the machine id may take seconds on a busy Mac); calling it again does
    /// nothing.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_timer != null || _stop.IsCancellationRequested) return;
            var now = Clock.GetUtcNow();
            ScheduleAt(Later(now, CheckInTiming.StudioFirstCheck), now, Clock.GetTimestamp());
            _timer = Clock.CreateTimer(_ => Tick(), null, CheckInTiming.StudioFirstCheck, CheckInTiming.Look);
        }
    }

    // the first look (5 s after the start): a check now, unless one succeeded within the last hour (then 24 h after it)
    private void FirstLook(DateTimeOffset now, long mono)
    {
        _started = true;
        Refresh(force: true);
        _seenSuccess = _record.LastSuccessUtc;
        _seenPending = _pending;
        if (_record.LastSuccessUtc is { } success && success <= now && now - success < CheckInTiming.RecentSuccess)
            ScheduleAt(Later(success, CheckInTiming.Jittered(CheckInTiming.Interval, CheckInTiming.IntervalJitter, _random)), now, mono);
        else
            ScheduleAt(now, now, mono);
    }

    /// <summary>Stops the loop (fs_shutdown, app exit): no new run starts; a run in flight gets at most
    /// <paramref name="grace"/> (2 s) to finish and is then cancelled. Returns whether nothing was left running.</summary>
    public bool Shutdown(TimeSpan? grace = null)
    {
        Task current;
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            current = _current;
        }
        bool finished;
        try { finished = current.Wait(grace ?? CheckInTiming.ExitGrace); }
        catch (Exception) { finished = true; }
        _stop.Cancel();
        return finished;
    }

    public void Dispose() => Shutdown(TimeSpan.Zero);

    // one look (on the timer): due decisions from memory and the state file's stamp; only a due look starts work
    private void Tick()
    {
        if (_stop.IsCancellationRequested) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;   // a run is in flight
        bool started = false;
        try
        {
            lock (_gate)
            {
                var now = Clock.GetUtcNow();
                long mono = Clock.GetTimestamp();
                if (!_started) FirstLook(now, mono);
                else
                {
                    Refresh(force: false);
                    Observe(now, mono);
                }
                bool deactivations = _pending > 0 &&
                                     (_deactivationsNow || now >= _deactivationsDue || Clock.GetElapsedTime(_deactivationsSince) >= _deactivationsWait);
                bool check = now >= _due || Clock.GetElapsedTime(_since) >= _wait;
                if (!deactivations && !check) return;
                started = true;
                Runs++;
                _current = Task.Run(() => RunAsync(deactivations, check));
            }
        }
        catch (Exception ex) { LastFault = ex; }
        finally
        {
            if (!started) Volatile.Write(ref _busy, 0);
        }
    }

    private async Task RunAsync(bool deactivations, bool check)
    {
        try
        {
            if (deactivations)
            {
                lock (_gate) _deactivationsNow = false;
                var sent = await _client.SendPendingDeactivationsAsync(interactive: false, _stop.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    var now = Clock.GetUtcNow();
                    if (sent.Pending > 0)
                    {
                        _deactivationFailures++;
                        var wait = CheckInTiming.Jittered(CheckInTiming.AfterFailure(_deactivationFailures), CheckInTiming.BackoffJitter, _random);
                        _deactivationsDue = Later(now, wait);
                        _deactivationsSince = Clock.GetTimestamp();
                        _deactivationsWait = wait;
                    }
                    else
                    {
                        _deactivationFailures = 0;
                        _deactivationsDue = DateTimeOffset.MaxValue;
                        _deactivationsWait = TimeSpan.MaxValue;
                    }
                    Refresh(force: true);
                    _seenPending = _pending;
                }
                Raise(DeactivationsSent, sent);
            }
            if (check)
            {
                var outcome = await _client.CheckInAsync(interactive: false, _stop.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    var now = Clock.GetUtcNow();
                    long mono = Clock.GetTimestamp();
                    TimeSpan wait;
                    if (outcome.Run == CheckInRun.Done && !outcome.Contact)
                    {
                        _failures++;
                        wait = CheckInTiming.Jittered(CheckInTiming.AfterFailure(_failures), CheckInTiming.BackoffJitter, _random);
                    }
                    else if (outcome.Run == CheckInRun.Skipped)
                        wait = CheckInTiming.Look;   // another process is checking: look again once its 60 s are over
                    else
                    {
                        // a verified answer; or nothing to check, checks turned off, no user folder: the normal interval
                        if (outcome.Run == CheckInRun.Done) _failures = 0;
                        wait = CheckInTiming.Jittered(CheckInTiming.Interval, CheckInTiming.IntervalJitter, _random);
                    }
                    ScheduleAt(Later(now, wait), now, mono);
                    Refresh(force: true);
                    _seenSuccess = _record.LastSuccessUtc;
                }
                Raise(Checked, outcome);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { LastFault = ex; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    // what other processes did: a newer success moves the next check to 24 h after it (a success time in the future counts
    // as long ago: due now); pending deactivations that appeared (a deactivation whose first post failed) are sent again
    // after the first backoff step
    private void Observe(DateTimeOffset now, long mono)
    {
        if (_record.LastSuccessUtc != _seenSuccess)
        {
            _seenSuccess = _record.LastSuccessUtc;
            if (_record.LastSuccessUtc is { } success)
            {
                if (success > now) ScheduleAt(now, now, mono);
                else
                {
                    _failures = 0;
                    ScheduleAt(Later(success, CheckInTiming.Jittered(CheckInTiming.Interval, CheckInTiming.IntervalJitter, _random)), now, mono);
                }
            }
        }
        if (_pending > _seenPending && !_deactivationsNow && _deactivationsWait == TimeSpan.MaxValue)
        {
            var wait = CheckInTiming.Jittered(CheckInTiming.AfterFailure(1), CheckInTiming.BackoffJitter, _random);
            _deactivationFailures = 1;
            _deactivationsDue = Later(now, wait);
            _deactivationsSince = mono;
            _deactivationsWait = wait;
        }
        _seenPending = _pending;
    }

    private void ScheduleAt(DateTimeOffset due, DateTimeOffset now, long mono)
    {
        _due = due;
        _since = mono;
        _wait = due > now ? due - now : TimeSpan.Zero;
    }

    // t + span, never past 9999-12-31T23:59:59Z (a clock set to the end of time must not throw here)
    private static DateTimeOffset Later(DateTimeOffset t, TimeSpan span) => LicenseState.AddSaturating(t, span);

    // the check record and the pending deactivations, read again only when the state file changed (size or time)
    private void Refresh(bool force)
    {
        if (_client.Store.Machine().M1 is not { } m1 || _client.Store.StatePath(m1) is not { } path)
        {
            _record = CheckRecord.None;
            _pending = 0;
            _stamp = null;
            return;
        }
        (string, long, DateTime)? stamp = null;
        try
        {
            var info = new FileInfo(path);
            stamp = info.Exists ? (path, info.Length, info.LastWriteTimeUtc) : (path, -1, DateTime.MinValue);
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { /* read it */ }
        if (!force && stamp != null && stamp == _stamp) return;
        var state = _client.Store.ReadState(m1);
        _record = state.Check;
        _pending = state.PendingDeactivations.Count(d => !d.Final);
        _stamp = stamp;
    }

    private void Raise<T>(EventHandler<T>? handler, T value)
    {
        try { handler?.Invoke(this, value); }
        catch (Exception ex) { LastFault = ex; }   // a listener's fault never stops the loop
    }
}

/// <summary>
/// The background check of the SDK, the CLI and the native library (licensing spec §8.8): at the first Guard.Enter or
/// License API call of a process, <see cref="EnsureStarted"/> sends the pending deactivations, and starts a check when
/// this computer's last success is 24 h old or more and its last attempt 1 h old or more; nothing waits for it, and it
/// returns at once (even the machine id is read in the background). Process exit (or fs_shutdown) waits at most 2 s for
/// it (<see cref="WaitForExit"/>). Hosts whose processes are too short-lived schedule `filmsense license checkin`.
/// </summary>
internal sealed class BackgroundChecks : IDisposable
{
    private static BackgroundChecks? _process;

    private readonly LicensingClient _client;
    private readonly CancellationTokenSource _stop = new();
    private Task _work = Task.CompletedTask;
    private int _started, _exitHooked;

    public BackgroundChecks(LicensingClient client) => _client = client ?? throw new ArgumentNullException(nameof(client));

    /// <summary>The process's one instance, made on first use with <paramref name="create"/> (the SDK's Guard, the CLI and
    /// the native library share it).</summary>
    public static BackgroundChecks ForProcess(Func<LicensingClient> create)
    {
        if (Volatile.Read(ref _process) is { } existing) return existing;
        var made = new BackgroundChecks(create());
        return Interlocked.CompareExchange(ref _process, made, null) ?? made;
    }

    /// <summary>The background work's last unexpected exception (a bug); null when none.</summary>
    public Exception? LastFault { get; private set; }
    /// <summary>What the background check came to; null while it runs, or when no check was due.</summary>
    public CheckInOutcome? Outcome { get; private set; }
    /// <summary>What the send of the pending deactivations came to; null while it runs.</summary>
    public PendingSendResult? Sent { get; private set; }
    /// <summary>Whether a check was due (decided in the background).</summary>
    public bool? CheckWasDue { get; private set; }
    internal Task Work => Volatile.Read(ref _work);

    /// <summary>
    /// The first call of a process starts the background work and returns at once; later calls do nothing (false).
    /// With <paramref name="hookProcessExit"/>, process exit waits at most 2 s for the work.
    /// </summary>
    public bool EnsureStarted(bool hookProcessExit = true)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return false;
        Volatile.Write(ref _work, Task.Run(RunAsync));
        if (hookProcessExit && Interlocked.Exchange(ref _exitHooked, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => WaitForExit();
        return true;
    }

    /// <summary>Whether this computer is due a background check (24 h since the last success, 1 h since the last
    /// attempt; none counts as never, a time in the future as long ago).</summary>
    public bool CheckDue()
    {
        if (_client.Store.Machine().M1 is not { } m1) return false;
        var record = _client.Store.ReadState(m1).Check;
        var now = _client.Clock.GetUtcNow();
        return CheckInTiming.AtLeast(record.LastSuccessUtc, CheckInTiming.BackgroundSuccessAge, now) &&
               CheckInTiming.AtLeast(record.LastAttemptUtc, CheckInTiming.BackgroundAttemptAge, now);
    }

    private async Task RunAsync()
    {
        try
        {
            Sent = await _client.SendPendingDeactivationsAsync(interactive: false, _stop.Token).ConfigureAwait(false);
            bool due = CheckDue();
            CheckWasDue = due;
            if (due) Outcome = await _client.CheckInAsync(interactive: false, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { LastFault = ex; }
    }

    /// <summary>Process exit or fs_shutdown: waits at most <paramref name="grace"/> (2 s) for the work in flight, then
    /// cancels it. Returns whether it had finished.</summary>
    public bool WaitForExit(TimeSpan? grace = null)
    {
        bool finished;
        try { finished = Work.Wait(grace ?? CheckInTiming.ExitGrace); }
        catch (Exception) { finished = true; }
        _stop.Cancel();
        return finished;
    }

    public void Dispose() => WaitForExit(TimeSpan.Zero);
}

/// <summary>This computer's check record as status output shows it (licensing spec §8.10, §8.12): `status --json`
/// "lastCheckin" and "pendingDeactivations", and the line "Last successful check-in &lt;time&gt;. Last attempt &lt;time&gt;:
/// &lt;reason&gt;". A failed check is shown only here (Details), never as a problem.</summary>
internal static class CheckInReport
{
    /// <summary>"lastCheckin": successUtc, attemptUtc (yyyy-MM-ddTHH:mm:ssZ, UTC, or null), host, error (the recorded
    /// "&lt;HTTP status or exception type&gt;: &lt;text&gt;", null after a success).</summary>
    public static JObject LastCheckin(CheckRecord record) => new()
    {
        ["successUtc"] = Time(record.LastSuccessUtc),
        ["attemptUtc"] = Time(record.LastAttemptUtc),
        ["host"] = record.Host is { } host ? host : JValue.CreateNull(),
        ["error"] = record.Error is { } error ? error : JValue.CreateNull(),
    };

    /// <summary>The §8.8 text of a recorded error (what follows "&lt;what&gt;: "); null after a success.</summary>
    public static string? ErrorText(string? recorded)
    {
        if (recorded is null) return null;
        int i = recorded.IndexOf(": ", StringComparison.Ordinal);
        return i < 0 ? recorded : recorded[(i + 2)..];
    }

    /// <summary>The CLI's and Copy details' time format: "2026-11-16 07:44".</summary>
    public const string CliTimeFormat = "yyyy-MM-dd HH:mm";

    /// <summary>"Last successful check-in &lt;time&gt;. Last attempt &lt;time&gt;: &lt;reason&gt;", with times in
    /// <paramref name="zone"/> (the caller passes TimeZoneInfo.Local) written with <paramref name="timeFormat"/> in the
    /// invariant culture (FS Studio's License page passes its own, "Nov 16, 2026, 7:44 AM"). When the last attempt is that
    /// success (no error since, begun no later than it), only "Last successful check-in &lt;time&gt;." is shown.</summary>
    public static string Line(CheckRecord record, TimeZoneInfo zone, string timeFormat = CliTimeFormat)
    {
        string success = record.LastSuccessUtc is { } s ? $"Last successful check-in {Local(s, zone, timeFormat)}." : "No successful check-in yet.";
        if (record.LastAttemptUtc is not { } a) return record.LastSuccessUtc is null ? "No check-in yet." : success;
        string? error = ErrorText(record.Error);
        if (error is null && record.LastSuccessUtc is { } last && a <= last) return success;
        return $"{success} Last attempt {Local(a, zone, timeFormat)}{(error is null ? "." : ": " + error)}";
    }

    /// <summary>"pendingDeactivations": activationId, licenseNumber, attempts, lastError, final, and the outbox document's
    /// path.</summary>
    public static JArray PendingDeactivations(LicenseState state, Func<string, string?> outboxPath) =>
        new(state.PendingDeactivations.Select(d => new JObject
        {
            ["activationId"] = d.ActivationId,
            ["licenseNumber"] = d.LicenseNumber,
            ["attempts"] = d.Attempts,
            ["lastError"] = d.LastError is { } e ? e : JValue.CreateNull(),
            ["final"] = d.Final,
            ["file"] = outboxPath(d.ActivationId) is { } p ? p : JValue.CreateNull(),
        }));

    private static JToken Time(DateTimeOffset? t) => t is { } v ? LicenseState.TimeText(v) : JValue.CreateNull();

    private static string Local(DateTimeOffset t, TimeZoneInfo zone, string format)
    {
        DateTimeOffset local;
        try { local = TimeZoneInfo.ConvertTime(t, zone); }
        catch (ArgumentException) { local = t; }
        try { return local.ToString(format, CultureInfo.InvariantCulture); }
        catch (FormatException) { return local.ToString(CliTimeFormat, CultureInfo.InvariantCulture); }
    }
}
