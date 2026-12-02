using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FilmSenseStudio.Services;

/// <summary>
/// Real FS-API client over TCP/IP. Commands are exchanged on the command socket (default port
/// 4000) framed with the leading bytes 3,2,1,&lt;commandId&gt;; dynamic measurement points are
/// streamed on the async data socket (port 4001) with a 3,2,1,99 header. Numbers are little-endian;
/// strings are length-prefixed ASCII. Implemented to the FS-API spec.
/// </summary>
public sealed partial class RealFsApiService : IFsApiService
{
    private const int AsyncPort = 4001;
    private const int DefaultTimeoutMs = 5000;
    private const int MeasurementTimeoutMs = 120000;
    // Auto calibration (cmd 61) can take up to ~20 s on the instrument; allow generous headroom.
    private const int CalibrationTimeoutMs = 60000;

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private DateTime _ioBusyUntilUtc;   // while a command holds _ioLock: the latest the instrument may still be running it
    private bool _anyReply;             // the current connection has answered a command (set under _ioLock)

    private TcpClient? _command;
    private NetworkStream? _stream;
    private TcpClient? _async;
    private CancellationTokenSource? _asyncCts;
    private Task? _asyncListenerTask;
    private string _host = "169.254.1.1";
    private IPAddress? _peer;   // the address the command socket reached: 4001 dials it (no second name lookup)
    private int _dynamicIndex;

    private FsConnectionState _state = FsConnectionState.Disconnected;

    // Monotonic connect-attempt counter. A newer ConnectAsync supersedes any in-flight one; the
    // superseded attempt must clean up ONLY after itself — without this guard, a slow dial to a
    // wrong address (e.g. the wizard auto-dialing a stale 169.254.x default) that failed AFTER the
    // user connected to the right unit would SetState(Error)+DisposeSockets and silently tear down
    // the healthy new session (seen on a fresh factory-PC install).
    private int _connectEpoch;

    public FsConnectionState ConnectionState => _state;

    public string? LastConnectError { get; private set; }

    public string Host => _host;

    public event EventHandler<FsConnectionState>? ConnectionStateChanged;
    public event EventHandler<IReadOnlyList<FsParameter>>? ParametersReceived;
    public event EventHandler<FsDynamicPoint>? DynamicPointReceived;

    // ---- Control claim (firmware 9.10, FsApiInfo.HasControlClaim) ----

    /// <summary>Claim control in the connect handshake when the firmware can (set before <see cref="ConnectAsync"/>).</summary>
    public bool ClaimControl { get; set; } = true;

    /// <summary>The name the instrument shows for this program while it holds control (printable ASCII, 63 characters).</summary>
    public string ClientName { get; set; } = $"Film Sense client on {Environment.MachineName}";

    private const int LeaseSeconds = 30;
    private const int HeartbeatTimeoutMs = 3000;
    private const int ReleaseTimeoutMs = 1000;
    private const int ClaimTimeoutMs = 15000;
    // The instrument serves one 4001 connection at a time and gives each one without a hello up to 1 s while a claim is held:
    // connections queued ahead of this one's can delay its ack by that much each.
    private const int HelloAckTimeoutMs = 15000;

    private volatile bool _holdsControl;
    private volatile FsControlState? _controlState;
    private uint? _bootId;                    // the last claim's: a new one after a reconnect means the instrument restarted
    private int _leaseSeconds = LeaseSeconds;
    private volatile bool _controlSettled;

    // While a connection's handshake runs, every other command waits for it to finish. A resume's first reply can take up
    // to the lease, the UI already shows Connected, and while a claim is held the instrument refuses (and drops) a
    // connection's commands until that connection has claimed. The handshake's own commands pass: their context carries
    // that handshake's completion source (HandshakeOwner). One left over from an older handshake exempts nothing.
    private static readonly AsyncLocal<TaskCompletionSource?> HandshakeOwner = new();
    private TaskCompletionSource _handshakeDone = CompletedHandshake();

    private static TaskCompletionSource CompletedHandshake()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.SetResult();
        return done;
    }
    private volatile bool _carryRun;
    private int _userDisconnects;

    public FsControlState? ControlState => _controlState;
    public bool HoldsControl => _holdsControl;
    public bool ControlSupported => _api2Info?.HasControlClaim == true;
    public bool ControlSettled => _controlSettled;
    public int UserDisconnects => Volatile.Read(ref _userDisconnects);
    public DateTime? ClaimRefusedUntil { get; private set; }
    public DateTime? DataStreamEndedUtc { get; private set; }

    /// <summary>A Real Time run is going that a resumed claim carries on (the handshake then leaves it running).</summary>
    public bool CarryRun
    {
        get => _carryRun;
        set => _carryRun = value;
    }

    public DateTime? ControlResumableUntil
    {
        get { lock (Identities) return _identity.ResumableUntil > DateTime.UtcNow ? _identity.ResumableUntil : null; }
    }

    public event EventHandler? ControlStateChanged;
    public event EventHandler<string>? InstrumentRestarted;
    public event EventHandler? DataStreamEnded;

    // ---- Claim identity: this process's key for each instrument, never stored ----
    // Shared by every RealFsApiService in the process (the SDK makes one per connect), so a reconnect within the window
    // resumes the claim. A released, lost or refused claim gets a new key: an old one (in an old Comm Log, say) then holds
    // nothing.

    private sealed class ClaimIdentity
    {
        public byte[] Key = RandomNumberGenerator.GetBytes(16);
        /// <summary>Until when (UTC) the instrument keeps an orphaned claim under <see cref="Key"/> for a reconnect.</summary>
        public DateTime? ResumableUntil;
        /// <summary>The latest <see cref="ResumableUntil"/> can be extended to (ExtendResumeWindow).</summary>
        public DateTime? ResumeCap;
        /// <summary>How many services in this process hold control under <see cref="Key"/> now (each counts once).</summary>
        public int Holders;

        public void Renew()
        {
            Key = RandomNumberGenerator.GetBytes(16);
            ResumableUntil = ResumeCap = null;
        }
    }

    private static readonly Dictionary<string, ClaimIdentity> Identities = new(StringComparer.OrdinalIgnoreCase);
    private ClaimIdentity _identity = new();   // the current host's (set at each connect)
    private ClaimIdentity? _heldIdentity;      // the identity whose Holders count this service, while it holds control

    private byte[] Key
    {
        get { lock (Identities) return _identity.Key; }
    }

    /// <summary>At connect: this host's identity. Its key is kept while a service in this process holds control under it
    /// or a resume window is open.</summary>
    private void UseIdentity(string host)
    {
        lock (Identities)
        {
            if (!Identities.TryGetValue(host, out var id)) Identities[host] = id = new ClaimIdentity();
            else if (id.Holders == 0 && !(id.ResumableUntil > DateTime.UtcNow)) id.Renew();
            _identity = id;
        }
    }

    /// <summary>This service holds control under its identity's key (claimed or resumed); counted once.</summary>
    private void AddHolder()
    {
        lock (Identities)
        {
            if (_heldIdentity is not null) return;
            _heldIdentity = _identity;
            _identity.Holders++;
        }
    }

    /// <summary>This service no longer holds control (released, lost or its connection closed).</summary>
    private void RemoveHolder()
    {
        lock (Identities)
        {
            if (_heldIdentity is null) return;
            _heldIdentity.Holders--;
            _heldIdentity = null;
        }
    }

    // The instrument notices a silent loss up to about 10 s after its last exchange (its TCP_USER_TIMEOUT), and starts the
    // lease only then: the window covers that. While the instrument serves other connections its lease stands still: a
    // resume attempt it took but never served extends the window once, by a lease plus the margin. Each attempt then waits
    // that long, more than the instrument's whole accept queue takes to drain (11 connections at about 3 s each), so an
    // attempt still not served is behind another program's session: the window ends, and its claim's reconnect with it.
    private const int ResumeMarginSeconds = 15;

    /// <summary>The connection is closing or lost while holding control: the instrument keeps the claim for its lease, and
    /// this key resumes it until then (plus a margin).</summary>
    /// <param name="busyUntilUtc">The latest the instrument may still be running the lost connection's command: it notices
    /// the loss, and starts the lease, only after that.</param>
    private void OpenResumeWindow(DateTime? busyUntilUtc = null)
    {
        var from = DateTime.UtcNow;
        if (busyUntilUtc > from) from = busyUntilUtc.Value;
        var until = from.AddSeconds(_leaseSeconds + ResumeMarginSeconds);
        lock (Identities) { _identity.ResumableUntil = until; _identity.ResumeCap = until.AddSeconds(_leaseSeconds + ResumeMarginSeconds); }
    }

    /// <summary>A resume attempt reached the instrument but got no reply (its wait ends with the window): the instrument is
    /// still serving something else (the connections queued ahead, which stop its lease), so the claim waits on. Keeps
    /// the window open a lease from now, up to its cap (one such extension per drop), unless the key has been renewed or
    /// the window closed since.</summary>
    private void ExtendResumeWindow()
    {
        var now = DateTime.UtcNow;
        var until = now.AddSeconds(_leaseSeconds + ResumeMarginSeconds);
        lock (Identities)
        {
            if (_identity.ResumeCap is not { } cap || now >= cap) return;
            if (until > cap) until = cap;
            if (!(_identity.ResumableUntil >= until)) _identity.ResumableUntil = until;
        }
    }

    private void CloseResumeWindow()
    {
        lock (Identities) _identity.ResumableUntil = _identity.ResumeCap = null;
    }

    /// <summary>The claim is over (released, lost or refused): a new key and no window.</summary>
    private void EndClaimIdentity()
    {
        lock (Identities) _identity.Renew();
    }

    public async Task<bool> ConnectAsync(string host, int port = 4000, CancellationToken cancellationToken = default)
    {
        int epoch = Interlocked.Increment(ref _connectEpoch);
        bool sameHost = string.Equals(host, _host, StringComparison.OrdinalIgnoreCase);
        if (_holdsControl)
        {
            // Another instrument: hand this one back first, or it stays locked for the lease. The same one: the close below
            // orphans the claim (once the command in flight returns), and the window lets this connect resume it instead of
            // being refused by it.
            if (!sameHost)
            {
                await ReleaseAsync(closing: true);
                // A newer connect or a Disconnect started meanwhile: it closes the previous connection itself, and the
                // sockets may already be its own.
                if (epoch != Volatile.Read(ref _connectEpoch))
                {
                    AppLog.Info($"Connect to {host}:{port} superseded while handing the previous instrument back — abandoning.");
                    return false;
                }
            }
            else OpenResumeWindow(_ioBusyUntilUtc);
        }
        await CloseAsync();   // not DisconnectAsync: reconnecting to the same unit resumes this program's claim
        if (epoch != _connectEpoch)
        {
            AppLog.Info($"Connect to {host}:{port} superseded while closing the previous connection — abandoning.");
            return false;
        }
        if (!sameHost) _bootId = null;   // another unit's isn't a restart
        _host = host;
        UseIdentity(host);
        // A resume waits for its turn: the instrument serves one connection at a time, and the dead one (or connections
        // queued ahead) can hold it until close to the end of the lease. Re-queuing every 5 s would only lose the place.
        bool resumeAttempt = ControlResumableUntil is not null;
        int firstReplyMs = ControlResumableUntil is { } resumeUntil
            ? (int)Math.Max(DefaultTimeoutMs, (resumeUntil - DateTime.UtcNow).TotalMilliseconds)
            : DefaultTimeoutMs;
        _zoneAverage = null;   // unknown until cmd 133 reports it
        _ledCount = 0;
        LastConnectError = null;
        ClaimRefusedUntil = null;
        _controlSettled = false;
        _anyReply = false;
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handshakeDone = handshake;
        SetState(FsConnectionState.Connecting);
        AppLog.Info($"Connecting to {host}:{port}...");

        try
        {
            // IPv4 only: the FS-1 listens on IPv4 alone (WtApp.cpp socket(AF_INET) for 4000/4001/4010). A dual-mode
            // socket tries the unit's mDNS IPv6 address first, which is refused, and Windows retries a refused SYN for
            // about 2 s per address (every connect by name took 2.1-2.5 s).
            _command = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            EnableKeepAlive(_command.Client);   // detect a dead/half-open instrument in ~10 s, not the OS default ~2 h
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(DefaultTimeoutMs);
                await _command.ConnectAsync(host, port, connectCts.Token);
            }

            // Superseded while dialing (a newer ConnectAsync ran): its leading close disposed our
            // client and the fields now belong to the newer attempt — walk away without touching them.
            if (epoch != _connectEpoch)
            {
                AppLog.Info($"Connect to {host}:{port} superseded by a newer connect — abandoning.");
                return false;
            }

            _stream = _command.GetStream();
            _peer = (_command.Client.RemoteEndPoint as IPEndPoint)?.Address;
            SetState(FsConnectionState.Connected);
            AppLog.Info($"Connected to {host}:{port}.");

            // Verify the link is actually live and clear any mode left over from a prior/abandoned
            // session. If the TCP socket opens but the instrument never answers a command, it is almost
            // certainly held by another FS-API client (only one is allowed) or wedged from a previous
            // session — report that clearly instead of letting the first real command drop the socket.
            if (!await HandshakeOnConnectAsync(epoch, handshake, firstReplyMs, cancellationToken))
            {
                if (epoch != _connectEpoch)   // superseded: the error and the state are the newer connect's
                {
                    AppLog.Info($"Connect to {host}:{port} superseded during its handshake — abandoning.");
                    return false;
                }
                if (LastConnectError is null)   // not a refused or closed connection (those say so themselves)
                {
                    if (resumeAttempt && !_anyReply) ExtendResumeWindow();   // taken but not served: the claim waits on
                    LastConnectError = "Reached the instrument on the network, but it did not respond. Another computer or " +
                        "program is probably connected to it (one at a time; with firmware 9.10 or later the instrument's " +
                        "web page names it). Press Connect again once it has disconnected. If nothing else is connected, " +
                        "power-cycle the instrument.";
                    AppLog.Warn($"FS-API handshake to {host} failed after TCP connect — instrument not responding (held/wedged?).");
                }
                if (_state == FsConnectionState.Connected) { SetState(FsConnectionState.Error); DisposeSockets(); }
                return false;
            }

            // The async data socket (port 4001) is opened on demand via StartDataStreamAsync(), only for
            // real dynamic measurements. Live alignment uses the command socket alone (Fast Mode →
            // Start Dynamic → Get Parms), so nothing competes with it on connect.
            return true;
        }
        catch (Exception ex)
        {
            if (epoch != _connectEpoch)
            {
                // A newer connect (or a Disconnect) superseded us, typically by disposing our dialing socket. The
                // sockets/state belong to it now — reporting Error or disposing here would kill ITS healthy session.
                AppLog.Info($"Connect to {host}:{port} superseded by a newer connect or a Disconnect ({ex.GetType().Name}) — abandoning.");
                return false;
            }
            AppLog.Error($"Connect to {host}:{port} failed", ex);
            // Failed after claiming (the caller's cancel while a clean-up command waited on a leftover run, say): the claim
            // is orphaned, and this key takes it back within the lease, counted from the command still running.
            if (_holdsControl) OpenResumeWindow(_ioBusyUntilUtc);
            DisposeSockets();   // first: a command still running on it then fails as a closed connection's, and the state set here stands
            // The caller's own cancel isn't a connection error.
            SetState(cancellationToken.IsCancellationRequested ? FsConnectionState.Disconnected : FsConnectionState.Error);
            return false;
        }
        finally
        {
            handshake.TrySetResult();   // commands waiting on this connection's handshake go on (or find it gone)
        }
    }

    /// <summary>
    /// Post-connect handshake: probe that the instrument actually answers (a held/wedged unit accepts
    /// the TCP socket but never replies, so the read times out and <see cref="WithIoAsync"/> drops us to
    /// Error — we detect that via the resulting state, independent of any status byte), read the firmware's
    /// API info, claim control when the firmware can (9.10), then best-effort clear what a prior abandoned
    /// session left (a run, Continuous, an alignment loop, an armed Fast Mode) so we start clean. A resumed
    /// claim keeps a run this program is carrying on (<see cref="CarryRun"/>); the rest is cleared, because the
    /// app's own state was reset by the drop while the instrument's was not.
    /// </summary>
    /// <param name="handshake">This connect's handshake completion source: this method's commands skip its gate.</param>
    /// <param name="firstReplyMs">How long the first command waits for its answer (longer for a resume).</param>
    private async Task<bool> HandshakeOnConnectAsync(int epoch, TaskCompletionSource handshake, int firstReplyMs, CancellationToken ct)
    {
        HandshakeOwner.Value = handshake;   // this method's commands skip its gate (it doesn't flow back to the caller)
        // Still this connect's connection: a failed command drops it, and a newer connect or a Disconnect replaces it.
        bool Live() => _state == FsConnectionState.Connected && epoch == _connectEpoch;
        // Liveness probe (cmd 28). Then 27, 100 and 103 back to back: while a claim is held, the instrument gives a
        // connection that hasn't claimed or resumed it only 2 s.
        await SimpleAsync(28, null, ct, firstReplyMs);
        if (!Live()) return false;                               // no response -> held / wedged

        await DetectApi2Async(ct);                               // FS-API v2 (firmware 9.x+)? First: the claim needs it
        if (!Live()) return false;

        FsClaimOutcome? claimed = null;
        if (ControlSupported)
        {
            if (ClaimControl)
            {
                uint? bootBefore = _bootId;
                var claim = await ClaimAsync(ct);
                if (claim?.Result == FsClaimOutcome.Refused)
                {
                    if (epoch == _connectEpoch)
                    {
                        ClaimRefusedUntil = DateTime.UtcNow.AddMilliseconds(claim.MsUntilFree);
                        LastConnectError = $"In use: {claim.HolderName} ({claim.HolderAddress}) controls the instrument. " +
                                           $"It becomes free in about {(claim.MsUntilFree + 999) / 1000} s if that program has stopped.";
                    }
                    return false;   // the instrument closes the connection; ConnectAsync reports Error
                }
                if (claim is not null)
                {
                    claimed = claim.Result;
                    var control = await GetControlStateAsync(ct);   // starts since power-up and the last crash
                    if (bootBefore is uint boot && boot != claim.BootId) RaiseRestarted(control);
                }
            }
            else await GetControlStateAsync(ct);   // who controls it, claim or not
            if (!Live()) return false;
        }

        // The instrument's own acquisition time and Zone Average, for the cmd 13 and 21 timeouts (this program may never
        // have set them, or set them on another connection). 133 with no mode only reads it.
        if (_api2Info is not null)
        {
            if (await GetStateAsync(ct) is { } now && float.IsFinite(now.AcquisitionTime))
                _acqSeconds = Math.Max(_acqSeconds, now.AcquisitionTime);
            await ZoneAverageAsync(null, ct);
        }

        // A fresh claim: cancel what the instrument's web page started (Cal/Test loops and the like): its banner page
        // can't cancel it any more. Never on a resume: the work running then is this program's own. Nor while a
        // calibration or a Mueller run goes on: it may be this program's own too, started on a connection whose claim has
        // lapsed since (an unattended waveplate calibration).
        if (claimed == FsClaimOutcome.Claimed && _api2Info?.Supports(102) == true && !await ProcedureRunningAsync(ct))
            await AbortAsync(ct);

        if (!(claimed == FsClaimOutcome.Resumed && CarryRun))
        {
            await StopDynamicAsync(ct);                          // end a leftover run (its end also clears its Fast Mode)
            await StopContinuousAsync(ct);                       // clear leftover Continuous state
        }
        // An alignment loop (v2 cmd 140) outlives a dropped session, a Disconnect or an app exit. Left running, the next
        // Start Dynamic blocks the FS-1's command thread for good: DynStartAcq clears Cancelled, then WakeUpThread
        // joins the alignment thread, which loops while(ApiAlignRun && !Cancelled). Also on a resume: the app ends live
        // alignment on a drop, and a loop never runs alongside a run (Start Dynamic stops it).
        if (Live() && _api2Info?.Supports(141) == true) await StopAlignAsync(ct);
        // A Fast Mode armed for a run that never started (the session dropped before Start Dynamic) outlives the session
        // too, and Stop Dynamic doesn't clear it: every measurement would scan only its LEDs, with no Psi/Delta, until
        // the FS-1's 300 s timeout. Cmd 67 with no LEDs disarms it (the FS-1 answers 1); not while a run acquires (a
        // carried-on Fast Mode run). FS-API v2 only (state flags).
        if (Live() && await GetStateAsync(ct) is { } st
            && st.Flags.HasFlag(FsStateFlags.FastMode) && !st.Flags.HasFlag(FsStateFlags.DynamicAcquiring))
            await SetFastModeAsync(false, 0, 0, Array.Empty<int>(), ct);
        return Live() && SettleControl();
    }

    /// <summary>The instrument is busy with a System Calibration (cmd 151), a straight-through or source waveplate calibration
    /// (157) or a Mueller run (171).</summary>
    private async Task<bool> ProcedureRunningAsync(CancellationToken ct)
    {
        if (await GetStateAsync(ct) is not { IsBusy: true }) return false;
        return (await GetSystemCalibrationAsync(ct))?.State == FsSystemCalState.Running
            || (await GetStraightThroughCalibrationAsync(ct))?.State == FsSystemCalState.Running
            || (await GetMuellerAsync(ct))?.State == FsMuellerState.Running;
    }

    /// <summary>End of a handshake: still connected (a clear command may itself have dropped us)? Then control is settled
    /// and the UI may show it.</summary>
    private bool SettleControl()
    {
        if (_state != FsConnectionState.Connected) return false;
        CloseResumeWindow();
        _controlSettled = true;
        Raise(() => ControlStateChanged?.Invoke(this, EventArgs.Empty), nameof(ControlStateChanged));
        return true;
    }

    /// <summary>Enables TCP keep-alive so a dead/half-open peer is detected in ~10 s (best-effort).</summary>
    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { /* keep-alive tuning is best-effort; not every option exists on every OS/runtime */ }
    }

    public async Task DisconnectAsync()
    {
        Interlocked.Increment(ref _userDisconnects);           // the app's automatic reconnects stop
        int epoch = Interlocked.Increment(ref _connectEpoch);  // a connect in flight is abandoned, not reported
        _carryRun = false;   // the next connect stops a leftover run, even one that resumes the claim
        // Hand control back first, so the instrument's web page and other programs needn't wait out the lease. Bounded: a
        // command in flight doesn't hold the Disconnect up (the instrument then waits out the lease).
        await ReleaseAsync(closing: true);
        // A connect started meanwhile has closed this connection itself, and the sockets may already be its own.
        if (epoch == Volatile.Read(ref _connectEpoch)) await CloseAsync();
    }

    /// <summary>Closes both sockets gracefully. Control isn't released: a reconnect with this program's key resumes it.</summary>
    private async Task CloseAsync()
    {
        await StopDataStreamAsync();
        DisposeSockets();
        SetState(FsConnectionState.Disconnected);
    }

    /// <summary>
    /// Opens the async data socket (port 4001) and AWAITS the TCP connection, then starts the read loop.
    /// Callers open 4001 before "Start Dynamic" (the first points aren't missed) and before Fast Mode. The
    /// sessions that ended right after Start Dynamic were not caused by a late 4001 connect: firmware 9.09
    /// and earlier crashed (and restarted) at Start Dynamic when no web page had opened since power-up.
    /// Returns true once 4001 is connected (or already streaming); false if not connected / the data socket
    /// could not be opened. Throws when the instrument refuses the stream (another program controls it).
    /// </summary>
    public async Task<bool> StartDataStreamAsync()
    {
        if (_asyncListenerTask is { IsCompleted: false }) return true;   // already streaming
        if (_state != FsConnectionState.Connected) return false;
        await StopDataStreamAsync();   // a stream whose read loop ended may still hold its socket; the FS-1 serves one 4001 client
        DataStreamEndedUtc = null;

        _asyncCts = new CancellationTokenSource();
        var token = _asyncCts.Token;
        NetworkStream stream;
        bool bound;
        try
        {
            stream = await ConnectAsyncDataSocketAsync(token);
            // While a claim is held, the instrument streams only to a socket bound with the owner's key. Never otherwise:
            // older firmware closes 4001 on any byte.
            bound = !(_holdsControl && ControlSupported) || await BindDataSocketAsync(stream, token);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                AppLog.Warn($"Async data socket failed to open ({_host}:{AsyncPort}): " +
                            (ex is OperationCanceledException ? "no answer" : $"{ex.GetType().Name}: {ex.Message}"));
            await StopDataStreamAsync();
            return false;
        }
        if (!bound)
        {
            await StopDataStreamAsync();
            throw new InvalidOperationException("The instrument refused the data stream: this program does not control the instrument.");
        }

        _asyncListenerTask = Task.Run(() => ReadLoopAsync(stream, token), token);
        return true;
    }

    /// <summary>Port 4001 hello (firmware 9.10): 3,2,1,98, 16, key; the answer is 3,2,1,98, status (0 = bound, 6 = refused,
    /// then closed). False when refused; throws when the answer is wrong or doesn't come within 15 s.</summary>
    private async Task<bool> BindDataSocketAsync(NetworkStream stream, CancellationToken token)
    {
        var hello = new byte[21];
        hello[0] = 3; hello[1] = 2; hello[2] = 1; hello[3] = 98; hello[4] = 16;
        Key.CopyTo(hello, 5);
        using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        ackCts.CancelAfter(HelloAckTimeoutMs);
        await stream.WriteAsync(hello, ackCts.Token);
        var ack = await ReadExactAsync(stream, 5, ackCts.Token);
        if (ack[0] != 3 || ack[1] != 2 || ack[2] != 1 || ack[3] != 98)
            throw new IOException("unexpected answer to the data stream's hello");
        if (ack[4] != 0) AppLog.Warn($"FS-API: the instrument refused the data stream (status {ack[4]}).");
        return ack[4] == 0;
    }

    /// <summary>Closes port 4001 and awaits full teardown (listener task + socket). See the interface.</summary>
    public async Task StopDataStreamAsync()
    {
        try { _asyncCts?.Cancel(); } catch { /* ignore */ }

        var task = _asyncListenerTask;
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* listener cancelled or timed out */ }
            _asyncListenerTask = null;
        }

        try { _async?.Dispose(); } catch { /* ignore */ }
        _async = null;
    }

    // ---- Simple / fixed commands ----------------------------------------

    public Task<bool> CommunicationCheckAsync(CancellationToken ct = default) => SimpleAsync(28, null, ct);
    public Task<bool> SetLockAsync(bool locked, CancellationToken ct = default) => SimpleAsync(10, new[] { (byte)(locked ? 1 : 0) }, ct);
    // cmd 66 (with cmd 65 in every firmware since 2.59): a 4-byte index into cmd 65's list, folders included. cmd 12 takes a
    // byte index into the top-level models only.
    public Task<bool> SetModelAsync(int modelIndex, CancellationToken ct = default) => SimpleAsync(66, BitConverter.GetBytes(modelIndex), ct);
    public Task<bool> SetAcquisitionTimeAsync(float seconds, CancellationToken ct = default)
    {
        _acqSeconds = Math.Clamp(seconds, 0f, 300f);   // the firmware clamps cmd 18 to 0..300 s
        return SimpleAsync(18, BitConverter.GetBytes(seconds), ct);
    }

    /// <summary>The acquisition time (the last Set Acq. Time, cmd 18, or the instrument's own when longer, read at connect)
    /// and Zone Average (v2 cmd 133; null = unknown, counted as on), for the timeouts of the commands that answer only
    /// when a measurement is done.</summary>
    private float _acqSeconds = 30f;
    private int? _zoneAverage;

    // The FS-1 answers Single Measurement (cmd 13) and Stop Dynamic (cmd 21) only once the measurement, or the point in
    // progress, and its fit are done: up to two acquisitions (stopping while paused takes one more), twice that with Zone
    // Average (high accuracy: two half-time ones plus polarizer moves). A fixed 120 s dropped the connection at long
    // times.
    private int MeasureTimeoutMs => Math.Max(MeasurementTimeoutMs, (int)(2 * _acqSeconds * ZoneFactor * 1000) + 60000);

    // Above the 9.10 firmware's own cmd 21 limit (2 × acq × zone factor + 30 s for the run to stop, then up to 30 s for its
    // save), so that answers 5 instead of the connection timing out here.
    private int StopTimeoutMs => Math.Max(MeasurementTimeoutMs, (int)(2 * _acqSeconds * ZoneFactor * 1000) + 90000);

    private int ZoneFactor => _zoneAverage == 0 ? 1 : 2;
    public Task<bool> SetScanPatternAsync(int index, CancellationToken ct = default) => SimpleAsync(69, BitConverter.GetBytes(index), ct);

    /// <summary>cmd 43 answers 1 = OK (the opposite of most commands); it blocks until the move ends.</summary>
    public async Task<bool> JogStageAsync(float dx, float dy, CancellationToken ct = default)
    {
        if (_api2Info is not { SupportsStage: true }) return false;   // never on a unit without a stage (see the interface)
        var payload = new byte[8];
        BitConverter.GetBytes(dx).CopyTo(payload, 0);
        BitConverter.GetBytes(dy).CopyTo(payload, 4);
        var resp = await ExecAsync(43, payload, 1, 60000, ct);
        return resp.Length == 1 && resp[0] == 1;
    }

    private int _ledCount;   // the instrument's LEDs from cmd 42 (0 = not read on this connection): Set Fast Mode's check

    public async Task<bool> SetFastModeAsync(bool noDarkCorrection, int acqTimeIndex, int gainIndex, IReadOnlyList<int> wavelengthIndices, CancellationToken ct = default)
    {
        var wvls = wavelengthIndices ?? Array.Empty<int>();
        // The FS-1 refuses more LEDs than it has without reading them, and they misframe the next command (4.14 also uses
        // an index unchecked, past its 8-entry table): nothing is sent then. No LEDs (the disarm) always goes.
        if (wvls.Count > 0)
        {
            if (_api2Info is null && _ledCount == 0) await GetNominalAoiAsync(ct);   // cmd 42 also gives the LED count
            int leds = _api2Info?.LedCount ?? _ledCount;
            if (wvls.Count > leds || wvls.Any(w => w < 0 || w >= leds))
            {
                AppLog.Warn($"FS-API cmd 67 not sent: LEDs {string.Join(",", wvls)} for an instrument with {leds}.");
                return false;
            }
        }
        var payload = new byte[4 + wvls.Count];
        payload[0] = (byte)(noDarkCorrection ? 1 : 0);
        payload[1] = (byte)acqTimeIndex;
        payload[2] = (byte)gainIndex;
        payload[3] = (byte)wvls.Count;
        for (int i = 0; i < wvls.Count; i++)
            payload[4 + i] = (byte)wvls[i];
        return await SimpleAsync(67, payload, ct);
    }

    // ---- Factory wavelength-cal service (legacy raw protocol, port 4010) ----
    //
    // The wavelength-cal commands are NOT part of the FS-API on port 4000 (there, cmd 10 = Set
    // Lock and cmd 12 = Set Model): they live on the instrument's legacy calibration service on
    // port 4010, with the original raw framing — one command byte + payload, one ack byte back
    // (reference: the factory tool CDemo.cpp, which drives FS-8/G8 wavelength cals this way).
    // The socket shares _host with the FS-API session. A cal-socket failure never kills the
    // FS-API session.
    //
    // CONNECT-PER-COMMAND, never held open: the instrument's cal service wedges on stale client
    // sessions (verified on hardware — a hung 4010 session refused all cal commands until the
    // ellipsometer was power-cycled, while the FS-API and spectrometer kept working). Each
    // command opens the socket, exchanges, and closes — milliseconds on the bench LAN, and the
    // firmware is never left holding a session an app crash or network hiccup would orphan.

    private const int CalPort = 4010;
    private TcpClient? _cal;
    private NetworkStream? _calStream;
    private readonly SemaphoreSlim _calLock = new(1, 1);

    /// <summary>Why the most recent cal-service command failed (surfaced in the Factory Setup
    /// status line — the factory floor should not need the log file), or null on success.</summary>
    public string? LastCalError { get; private set; }

    /// <summary>Legacy cal cmd 10 "Set LED": LED index 0..7 = only that LED on; 9 = all LEDs off
    /// (the dark state, for dark/background captures); 10 = all LEDs cycling (the normal idle).</summary>
    public Task<bool> SetCalibrationLedAsync(int? ledIndex, bool dark = false, CancellationToken ct = default)
    {
        byte state = ledIndex is int i ? (byte)i : dark ? (byte)9 : (byte)10;
        return CalCommandAsync(new byte[] { 10, state }, $"SetLED({state})", ct);
    }

    /// <summary>Legacy cal cmd 12 "Write LED lineshape", one command per LED (ascending λ).
    /// Payload = LED index + 9 float32 LE in the legacy order:
    /// En, Br, ExpL, ExpR, Amp, Err, MixL, MixR, Asym.</summary>
    public async Task<bool> SendLedLineshapesAsync(IReadOnlyList<Data.LedFitResult> fits, CancellationToken ct = default)
    {
        var commands = new List<(byte[] Frame, string What)>(fits.Count);
        for (int i = 0; i < fits.Count; i++)
        {
            var f = fits[i];
            var s = f.Shape;
            float[] dat =
            {
                (float)s.P, (float)s.W, (float)s.E_L, (float)s.E_R,
                (float)f.Amplitude, (float)f.ErrOverAmp, (float)s.E_L2, (float)s.E_R2, (float)s.S,
            };
            if (RefusedLineshape(dat) is { } why)
            {
                LastCalError = $"Nothing was sent: the instrument refuses LED {i + 1}'s lineshape ({why}).";
                AppLog.Warn($"SendLedLineshapesAsync: LED {i + 1} not sendable ({why}); nothing sent.");
                return false;
            }
            var frame = new byte[2 + 9 * 4];
            frame[0] = 12;
            frame[1] = (byte)i;
            Buffer.BlockCopy(dat, 0, frame, 2, 9 * 4);
            commands.Add((frame, $"WriteLineshape(LED {i}, P {s.P:F2})"));
        }

        // Send all lineshapes over ONE connection (connect-per-BATCH, not per-command): 8 separate
        // connect/close cycles on the cal socket was what made "Send to instrument" slow. The wedge
        // risk the connect-per-command guarded against is a stale/long-held session, not a quick
        // burst that closes right after — so one short-lived batch connection is safe.
        bool ok = await CalBatchAsync(commands, ct);
        if (ok)
            AppLog.Info($"SendLedLineshapesAsync: wrote {fits.Count} LED lineshapes to {_host}:{CalPort}.");
        return ok;
    }

    private static readonly string[] LineshapeNames = { "P", "W", "E_L", "E_R", "Amp", "RMSE", "E_L2", "E_R2", "S" };

    /// <summary>Why the instrument would refuse this cmd 12 lineshape (in the frame's order), or null. The firmware (main.c)
    /// takes only finite values, P 250–1100 nm and W, E_L, E_R above 0; it refuses another by closing the connection, with
    /// the LEDs before it written already.</summary>
    private static string? RefusedLineshape(float[] dat)
    {
        for (int k = 0; k < dat.Length; k++)
            if (!float.IsFinite(dat[k])) return $"{LineshapeNames[k]} is not a valid number";
        if (!(dat[0] >= 250 && dat[0] <= 1100)) return $"P {dat[0]:0.#} nm is outside 250–1100 nm";
        for (int k = 1; k <= 3; k++)
            if (!(dat[k] > 0)) return $"{LineshapeNames[k]} is not above 0";
        return null;
    }

    /// <summary>Sends a sequence of raw cal-service frames over a SINGLE connection (open once,
    /// send + read each 1-byte ack, close once). Serialized by <see cref="_calLock"/>; the socket
    /// is always disposed on exit so the firmware is never left holding a session.</summary>
    private async Task<bool> CalBatchAsync(IReadOnlyList<(byte[] Frame, string What)> commands, CancellationToken ct)
    {
        await _calLock.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Each cmd 12 first waits up to 5 s for the previous one's remount, then writes WvlCal.txt durably (firmware 9.17).
            timeout.CancelAfter(Math.Max(DefaultTimeoutMs, 2000 + commands.Count * 6000));
            if (!await EnsureCalConnectedAsync(timeout.Token)) return false;

            foreach (var (frame, what) in commands)
            {
                try
                {
                    await _calStream!.WriteAsync(frame, timeout.Token);
                    var ack = new byte[1];
                    int n = await _calStream.ReadAsync(ack, timeout.Token);
                    if (n != 1) throw new IOException("cal service closed the socket");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    AppLog.Error($"Cal service {what} failed ({_host}:{CalPort})", ex);
                    LastCalError = ex is OperationCanceledException
                        ? $"The calibration service at {_host}:{CalPort} accepted the connection but did not acknowledge '{what}' within the timeout. Power-cycle the ellipsometer if this persists."
                        : $"The calibration service at {_host}:{CalPort} failed on '{what}': {ex.Message}";
                    return false;
                }
            }

            LastCalError = null;
            return true;
        }
        finally
        {
            DisposeCalSocket();
            _calLock.Release();
        }
    }

    /// <summary>Sends one raw frame on the cal socket and reads the 1-byte ack (the legacy tool
    /// never inspects the ack value, only that it arrives). Opens the connection for this command
    /// and always closes it before returning (see the wedge note above).</summary>
    private async Task<bool> CalCommandAsync(byte[] frame, string what, CancellationToken ct)
    {
        await _calLock.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DefaultTimeoutMs);
            if (!await EnsureCalConnectedAsync(timeout.Token)) return false;
            try
            {
                await _calStream!.WriteAsync(frame, timeout.Token);
                var ack = new byte[1];
                int n = await _calStream.ReadAsync(ack, timeout.Token);
                if (n != 1) throw new IOException("cal service closed the socket");
                LastCalError = null;
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                AppLog.Error($"Cal service {what} failed ({_host}:{CalPort})", ex);
                LastCalError = ex is OperationCanceledException
                    ? $"The calibration service at {_host}:{CalPort} accepted the connection but did not acknowledge the command within {DefaultTimeoutMs / 1000} s. Power-cycle the ellipsometer if this persists."
                    : $"The calibration service at {_host}:{CalPort} failed mid-command: {ex.Message}";
                return false;
            }
        }
        finally
        {
            DisposeCalSocket();   // never leave a session for the firmware to wedge on
            _calLock.Release();
        }
    }

    private async Task<bool> EnsureCalConnectedAsync(CancellationToken ct)
    {
        if (_cal is { Connected: true } && _calStream != null) return true;
        DisposeCalSocket();
        if (_state != FsConnectionState.Connected)
        {
            AppLog.Warn($"Cal service ({CalPort}) requested without an instrument connection.");
            LastCalError = "No instrument connection — press Connect first.";
            return false;
        }

        try
        {
            // The address the command socket reached, over IPv4 (no second name lookup): while this program controls
            // the instrument (firmware 9.10), port 4010 takes commands only from the controlling program's address.
            // One bounded retry absorbs a brief refusal while the firmware releases a prior session.
            for (int attempt = 0; ; attempt++)
            {
                var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                try
                {
                    if (_peer is { } peer) await client.ConnectAsync(peer, CalPort, ct);
                    else await client.ConnectAsync(_host, CalPort, ct);
                    _cal = client;
                    _calStream = client.GetStream();
                    AppLog.Info($"Cal service connected ({_host}:{CalPort}).");
                    return true;
                }
                catch (Exception) when (attempt == 0 && !ct.IsCancellationRequested)
                {
                    client.Dispose();
                    await Task.Delay(200, ct);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"Cal service connect failed ({_host}:{CalPort})", ex);
            LastCalError = $"The instrument did not accept a connection on calibration port {CalPort} " +
                $"({_host}) — {(ex is OperationCanceledException ? "no response (timeout)" : ex.Message)}. " +
                "The cal service wedges on stale sessions — power-cycle the ellipsometer and retry.";
            DisposeCalSocket();
            return false;
        }
    }

    private void DisposeCalSocket()
    {
        try { _calStream?.Dispose(); } catch { /* ignore */ }
        try { _cal?.Dispose(); } catch { /* ignore */ }
        _calStream = null;
        _cal = null;
    }
    public Task<bool> SingleMeasurementAsync(CancellationToken ct = default) => SimpleAsync(13, null, ct, MeasureTimeoutMs);
    public Task<bool> SingleMeasurementStartAsync(CancellationToken ct = default) => SimpleAsync(38, null, ct);
    public Task<bool> StartContinuousAsync(CancellationToken ct = default) => SimpleAsync(15, null, ct);
    public Task<bool> StopContinuousAsync(CancellationToken ct = default) => SimpleAsync(16, null, ct);
    public Task<bool> StartDynamicAsync(CancellationToken ct = default) { _dynamicIndex = 0; return SimpleAsync(17, null, ct); }

    public async Task<FsStopResult> StopDynamicAsync(CancellationToken ct = default)
    {
        var resp = await ExecAsync(21, null, 1, StopTimeoutMs, ct);
        if (resp.Length != 1) return FsStopResult.Failed;
        switch (resp[0])
        {
            case 0: return FsStopResult.Stopped;
            case 1: return FsStopResult.NoRun;
            case 5:
                AppLog.Warn("FS-API cmd 21: the instrument did not stop in time (still acquiring at its limit); the connection stays up.");
                return FsStopResult.NotStoppedInTime;
            default:
                AppLog.Warn($"FS-API cmd 21 returned status {resp[0]}.");
                return FsStopResult.Failed;
        }
    }
    public Task<bool> PauseDynamicAsync(CancellationToken ct = default) => SimpleAsync(22, null, ct);
    public Task<bool> ResumeDynamicAsync(CancellationToken ct = default) => SimpleAsync(23, null, ct);
    public Task<bool> TriggerDynamicAsync(CancellationToken ct = default) => SimpleAsync(24, null, ct);

    public async Task<bool> SingleMeasurementInProgressAsync(CancellationToken ct = default)
    {
        var resp = await ExecAsync(39, null, 1, DefaultTimeoutMs, ct);
        return resp.Length == 1 && resp[0] == 1;
    }

    public async Task<FsVersionInfo?> GetVersionAsync(CancellationToken ct = default)
    {
        return await WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, 27, null, token);
            string version = await ReadStringAsync(stream, token);
            string serial = await ReadStringAsync(stream, token);
            return (FsVersionInfo?)new FsVersionInfo(version, serial);
        }, DefaultTimeoutMs, ct, null, "cmd 27 (version)");
    }

    public async Task<FsHardwareStatus?> GetHardwareStatusAsync(CancellationToken ct = default)
    {
        var resp = await ExecAsync(60, null, 8, DefaultTimeoutMs, ct);
        if (resp.Length != 8) return null;
        return new FsHardwareStatus(BitConverter.ToInt32(resp, 0), BitConverter.ToInt32(resp, 4));
    }

    public async Task<double?> GetNominalAoiAsync(CancellationToken ct = default)
    {
        // cmd 42 (every firmware since 2.x): f64 NomAngle, i32 nWvls, then 7 f64 lineshape terms per LED. All of it is
        // read, so nothing is left on the socket for the next command (the drain after each command is the backstop).
        return await WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, 42, null, token);
            var head = await ReadExactAsync(stream, 12, token);
            double angle = BitConverter.ToDouble(head, 0);
            int leds = BitConverter.ToInt32(head, 8);
            if (leds is > 0 and <= 64)
            {
                await ReadExactAsync(stream, leds * 7 * 8, token);
                _ledCount = leds;
            }
            return double.IsFinite(angle) && angle is > 0 and < 90 ? angle : (double?)null;
        }, DefaultTimeoutMs, ct, null, "cmd 42 (nominal AOI)");
    }

    public async Task<Data.LedLineshape[]?> GetLedLineshapesAsync(CancellationToken ct = default)
    {
        // cmd 42: f64 NomAngle, i32 nWvls, then per LED its 7 wavelength-cal terms as f64: P, W, L, R, L2, R2, Asym.
        return await WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, 42, null, token);
            var head = await ReadExactAsync(stream, 12, token);
            int leds = BitConverter.ToInt32(head, 8);
            if (leds is not (> 0 and <= 64)) return null;
            var terms = await ReadExactAsync(stream, leds * 7 * 8, token);
            _ledCount = leds;
            double T(int led, int k) => BitConverter.ToDouble(terms, (led * 7 + k) * 8);
            return Enumerable.Range(0, leds).Select(i => new Data.LedLineshape
            {
                P = T(i, 0), W = T(i, 1), E_L = T(i, 2), E_R = T(i, 3), E_L2 = T(i, 4), E_R2 = T(i, 5), S = T(i, 6),
            }).ToArray();
        }, DefaultTimeoutMs, ct, null, "cmd 42 (LED lineshapes)");
    }

    public async Task<FsSignalParms?> GetSignalParmsAsync(CancellationToken ct = default)
    {
        // cmd 31 "Get Signal Parms" acquires once and returns FOUR little-endian floats (16 bytes)
        // for the reference (+45) polarizer position: AveInt, AlignX, AlignY, Temp.
        //
        // HARDWARE-VERIFIED (fs40.local, firmware 4.10, Aug 2026): the response is 16 bytes, not
        // 64. An earlier revision read 64 bytes on the assumption of a 4-position layout
        // (AveInt0..3, AlignX0..3, …); the extra 48 bytes never arrive, so ReadExactAsync(64)
        // blocked until the 5 s command timeout, and the timeout's cancellation tore down the
        // command socket — THE "connection error" hit whenever live alignment called this
        // (raw-socket probe: cmd 31 → 16 bytes, 0 trailing; then fast-mode dynamic ran clean).
        // ExecAsync runs inside WithIoAsync, which drains any leftover bytes after the read — so a
        // firmware that DOES send the old 64-byte layout is handled: we take the first 16 (the
        // reference position) and the trailing 48 are cleared before the next command.
        // It measures first (the acquisition time, with Zone Average), so it gets the measurement timeout.
        var resp = await ExecAsync(31, null, 16, MeasureTimeoutMs, ct);
        if (resp.Length != 16) return null;

        return new FsSignalParms(
            BitConverter.ToSingle(resp, 0),    // AveInt
            BitConverter.ToSingle(resp, 4),    // AlignX
            BitConverter.ToSingle(resp, 8),    // AlignY
            BitConverter.ToSingle(resp, 12));  // Temp
    }

    public async Task<FsDynamicStatus?> GetDynamicStatusAsync(CancellationToken ct = default)
    {
        var resp = await ExecAsync(56, null, 5, DefaultTimeoutMs, ct);
        if (resp.Length != 5) return null;
        return new FsDynamicStatus(resp[0] == 1, BitConverter.ToInt32(resp, 1));
    }

    public async Task<IReadOnlyList<FsModel>> GetModelsAsync(CancellationToken ct = default)
    {
        return await WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, 65, null, token);
            int count = await ReadInt32Async(stream, token);
            // Each name takes at least its length byte of the instrument's one-buffer reply: a larger count was misread.
            if (count is < 0 or > CommandBufferBytes) throw new IOException($"FS-API cmd 65: implausible model count {count}.");
            var list = new List<FsModel>();
            for (int i = 0; i < count; i++)
            {
                string name = await ReadStringAsync(stream, token);
                string? folder = null;
                int slash = name.IndexOf('/');
                if (slash >= 0)
                {
                    folder = name.Substring(0, slash);
                    name = name.Substring(slash + 1);
                }

                list.Add(new FsModel(i, name, folder));
            }

            return (IReadOnlyList<FsModel>)list;
        }, DefaultTimeoutMs, ct, Array.Empty<FsModel>(), "cmd 65 (models)");
    }

    public Task<IReadOnlyList<FsParameter>> GetParmsAsync(CancellationToken ct = default) => ReadParameterListAsync(14, null, ct);

    public Task<IReadOnlyList<FsParameter>> GetDynamicParameterResultsAsync(int pointIndex, CancellationToken ct = default)
        => ReadParameterListAsync(59, BitConverter.GetBytes(pointIndex), ct);

    public Task<bool> SaveSingleMeasurementAsync(string folder, string fileName, CancellationToken ct = default)
        => SimpleAsync(19, EncodeFolderAndFile(folder, fileName), ct);

    public Task<bool> OpenSingleMeasurementAsync(string folder, string fileName, CancellationToken ct = default)
        => SimpleAsync(30, EncodeFolderAndFile(folder, fileName), ct);

    // The instrument sends a measurement's file from its command buffer in one piece.
    public Task<byte[]?> SaveSingleMeasurementExternalAsync(CancellationToken ct = default) => ReadByteBlockAsync(44, ct, maxBytes: CommandBufferBytes);
    // The instrument writes the whole run to its storage first, then sends it: a long Fast Mode run is tens of MB.
    public Task<byte[]?> SaveDynamicMeasurementsExternalAsync(CancellationToken ct = default) => ReadByteBlockAsync(46, ct, 600000);

    public Task<bool> StartAutoCalibrationAsync(float nominalThicknessNm, float nominalAngleDeg, CancellationToken ct = default)
    {
        var payload = new byte[8];
        Buffer.BlockCopy(BitConverter.GetBytes(nominalThicknessNm), 0, payload, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(nominalAngleDeg), 0, payload, 4, 4);
        // The instrument may not return the status byte until the calibration finishes (up to ~20 s
        // on some firmware), so use the long calibration timeout rather than the default 5 s.
        return SimpleAsync(61, payload, ct, CalibrationTimeoutMs);
    }

    public async Task<int?> GetCalibrationStatusAsync(CancellationToken ct = default)
    {
        var resp = await ExecAsync(62, null, 4, DefaultTimeoutMs, ct);
        if (resp.Length != 4) return null;
        return BitConverter.ToInt32(resp, 0);
    }

    public async Task<FsCalibrationResults?> GetCalibrationResultsAsync(CancellationToken ct = default)
    {
        var resp = await ExecAsync(64, null, 60, DefaultTimeoutMs, ct);
        if (resp.Length != 60) return null;
        return new FsCalibrationResults(
            BitConverter.ToSingle(resp, 0),
            BitConverter.ToSingle(resp, 4),
            BitConverter.ToSingle(resp, 8),
            BitConverter.ToSingle(resp, 12),
            BitConverter.ToSingle(resp, 16),
            BitConverter.ToSingle(resp, 20),
            BitConverter.ToSingle(resp, 24),
            BitConverter.ToSingle(resp, 28),
            BitConverter.ToSingle(resp, 32),
            BitConverter.ToSingle(resp, 36),
            BitConverter.ToSingle(resp, 40),
            BitConverter.ToSingle(resp, 44),
            BitConverter.ToSingle(resp, 48),
            BitConverter.ToSingle(resp, 52),
            BitConverter.ToSingle(resp, 56));
    }

    // ---- Parsing helpers -------------------------------------------------

    private Task<IReadOnlyList<FsParameter>> ReadParameterListAsync(byte id, byte[]? payload, CancellationToken ct)
    {
        return WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, id, payload, token);
            int numParms = await ReadByteAsync(stream, token);
            var list = new List<FsParameter>(Math.Max(0, numParms));
            for (int i = 0; i < numParms; i++)
            {
                string name = await ReadStringAsync(stream, token);
                var valueBuf = await ReadExactAsync(stream, 4, token);
                list.Add(new FsParameter(name, BitConverter.ToSingle(valueBuf, 0)));
            }

            return (IReadOnlyList<FsParameter>)list;
        }, DefaultTimeoutMs, ct, Array.Empty<FsParameter>(), $"cmd {id} (parms)");
    }

    // The instrument's command buffer (maxbuf in WtApp.cpp, 100 000 bytes in every firmware): a reply sent from it in one
    // piece can't be longer.
    private const int CommandBufferBytes = 100000;

    private Task<byte[]?> ReadByteBlockAsync(byte id, CancellationToken ct, int timeoutMs = MeasurementTimeoutMs, int maxBytes = 1 << 30)
    {
        return WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, id, null, token);
            int count = await ReadInt32Async(stream, token);
            if (count <= 0) return (byte[]?)null;
            // A length past what the instrument sends was misread (the stream is out of step): drop rather than allocate it.
            if (count > maxBytes) throw new IOException($"FS-API cmd {id}: implausible data length {count}.");
            return await ReadExactAsync(stream, count, token);
        }, timeoutMs, ct, null, $"cmd {id} (block)");
    }

    private static byte[] EncodeFolderAndFile(string folder, string fileName)
    {
        var f = Encoding.ASCII.GetBytes(folder ?? "Default");
        var n = Encoding.ASCII.GetBytes(fileName ?? "data");
        var buf = new byte[1 + f.Length + 1 + n.Length];
        int o = 0;
        buf[o++] = (byte)f.Length;
        Array.Copy(f, 0, buf, o, f.Length); o += f.Length;
        buf[o++] = (byte)n.Length;
        Array.Copy(n, 0, buf, o, n.Length);
        return buf;
    }

    // ---- Low-level command/IO -------------------------------------------

    private async Task<bool> SimpleAsync(byte id, byte[]? payload, CancellationToken ct, int timeoutMs = DefaultTimeoutMs)
    {
        var resp = await ExecAsync(id, payload, 1, timeoutMs, ct);
        bool ok = resp.Length == 1 && resp[0] == 0;
        if (resp.Length == 1 && resp[0] != 0)
            AppLog.Warn($"FS-API cmd {id} returned status {resp[0]} (non-OK).");
        return ok;
    }

    private Task<byte[]> ExecAsync(byte id, byte[]? payload, int responseLen, int timeoutMs, CancellationToken ct)
    {
        return WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, id, payload, token);
            return await ReadExactAsync(stream, responseLen, token);
        }, timeoutMs, ct, Array.Empty<byte>(), $"cmd {id}");
    }

    /// <param name="ct">Stops the command only until it is sent. After that the caller stops waiting at once, but the exchange
    /// runs on to its reply (or its timeout drops the connection) and holds the connection until then: a reply left on the
    /// socket would be read as the next command's.</param>
    /// <param name="dropOnFailure">False only when the caller closes the connection next (Disconnect's release): a failure
    /// then mustn't report a drop, which would start an automatic reconnect.</param>
    /// <param name="lockWaitMs">How long to wait for a command in flight before giving up (skipped: failureValue).</param>
    private async Task<T> WithIoAsync<T>(Func<NetworkStream, CancellationToken, Task<T>> op, int timeoutMs, CancellationToken ct, T failureValue,
        string label = "io", bool dropOnFailure = true, int lockWaitMs = Timeout.Infinite)
    {
        // A handshake that a newer connect replaced sends nothing more: the connection is the newer one's.
        if (HandshakeOwner.Value is { Task.IsCompleted: false } mine && !ReferenceEquals(mine, _handshakeDone))
        {
            AppLog.Warn($"FS-API {label} skipped: a newer connect replaced the connection whose handshake sent it.");
            return failureValue;
        }
        // A command issued while a connection's handshake runs waits for it, unless it is that handshake's own (see
        // HandshakeOwner). Looped: the connection may have been replaced by a newer one whose handshake is now running.
        while (_handshakeDone is { Task.IsCompleted: false } done && !ReferenceEquals(HandshakeOwner.Value, done))
        {
            try
            {
                await (lockWaitMs == Timeout.Infinite
                    ? done.Task.WaitAsync(ct)
                    : done.Task.WaitAsync(TimeSpan.FromMilliseconds(lockWaitMs), ct));
            }
            catch (TimeoutException)
            {
                AppLog.Warn($"FS-API {label} skipped: the connection's handshake was still running after {lockWaitMs} ms.");
                return failureValue;
            }
        }

        // The connection this command is for. A newer connect (or a Disconnect) may close it while the command waits or
        // runs; then the command must neither run on the next connection nor tear that one down.
        var stream = _stream;
        if (stream is null || _state != FsConnectionState.Connected)
        {
            AppLog.Warn($"FS-API {label} skipped: not connected (state={_state}).");
            return failureValue;
        }

        if (!await _ioLock.WaitAsync(lockWaitMs, ct))
        {
            AppLog.Warn($"FS-API {label} skipped: a command in flight still held the connection after {lockWaitMs} ms.");
            return failureValue;
        }
        // Re-check under the lock: while this call waited, the command ahead of it may have failed and dropped the
        // connection (HandleIoFailure nulls the stream), or a newer connect replaced it.
        if (!ReferenceEquals(_stream, stream) || _state != FsConnectionState.Connected)
        {
            _ioLock.Release();
            AppLog.Warn($"FS-API {label} skipped: the connection dropped while it waited (state={_state}).");
            return failureValue;
        }
        if (ct.IsCancellationRequested)   // the last point a cancel stops the command: nothing is sent yet
        {
            _ioLock.Release();
            ct.ThrowIfCancellationRequested();
        }
        return await ExchangeAsync(op, stream, timeoutMs, failureValue, label, dropOnFailure).WaitAsync(ct);
    }

    /// <summary>One command's exchange on <paramref name="stream"/>, under <see cref="_ioLock"/> (taken by
    /// <see cref="WithIoAsync"/>, released here once the reply is read or the connection is dropped). Only its own timeout
    /// ends it, never the caller's cancel.</summary>
    private async Task<T> ExchangeAsync<T>(Func<NetworkStream, CancellationToken, Task<T>> op, NetworkStream stream, int timeoutMs,
        T failureValue, string label, bool dropOnFailure)
    {
        var startedUtc = DateTime.UtcNow;   // with timeoutMs: until when the instrument may run this command (HandleIoFailure)
        _ioBusyUntilUtc = startedUtc.AddMilliseconds(timeoutMs);
        try
        {
            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            var result = await op(stream, timeoutCts.Token);
            if (ReferenceEquals(_stream, stream)) _anyReply = true;   // a replaced connection's late reply isn't the current one's
            DrainCommandSocket(stream);   // discard any leftover/over-length bytes so the next command starts clean
            return result;
        }
        catch (OperationCanceledException)
        {
            // Timeout (the only cancel here): the instrument accepted the command but never sent the (full) response in time.
            AppLog.Error($"FS-API {label} TIMED OUT after {timeoutMs} ms (instrument went silent mid-response); dropping connection.");
            if (dropOnFailure) HandleIoFailure(stream, startedUtc, timeoutMs);
            return failureValue;
        }
        catch (EndOfStreamException ex)
        {
            // The instrument GRACEFULLY closed the command socket (sent a FIN): our read hit end-of-stream.
            // This is the instrument ending the session on its side — NOT a timeout, NOT a network reset.
            // Right after Start Dynamic it was fs-1 crashing and restarting: firmware 9.09 and earlier started
            // the Real Time engine only once a web page had opened since power-up. Logged distinctly so this is
            // unmistakable in the diagnostics.
            AppLog.Error($"FS-API {label}: instrument GRACEFULLY CLOSED the command socket (FIN / end-of-stream) — it ended the session itself (not a timeout or network reset). Dropping connection.", ex);
            // It closes a connection only once its command has returned (and has orphaned a claim then): the lease runs from now.
            if (dropOnFailure) { NoteClosedAtConnect(stream); HandleIoFailure(stream, DateTime.UtcNow, 0); }
            return failureValue;
        }
        catch (IOException ex)
        {
            var code = (ex.InnerException as SocketException)?.SocketErrorCode;
            // Windows reports the instrument's close followed by the RST answering this program's bytes as
            // ConnectionAborted when that RST is in before the read (always on loopback): within milliseconds of the
            // send, where a local abort (failed retransmissions, keep-alive) comes seconds later.
            bool reset = code == SocketError.ConnectionReset
                || (code == SocketError.ConnectionAborted && DateTime.UtcNow - startedUtc < TimeSpan.FromSeconds(2));
            string how = reset ? "remote RST / forcibly closed by the instrument" : ex.GetType().Name;
            AppLog.Error($"FS-API {label} IO error ({how}); dropping connection.", ex);
            if (dropOnFailure) { if (reset) NoteClosedAtConnect(stream); HandleIoFailure(stream, startedUtc, timeoutMs); }
            return failureValue;
        }
        catch (SocketException ex)
        {
            AppLog.Error($"FS-API {label} socket error ({ex.SocketErrorCode}); dropping connection.", ex);
            if (dropOnFailure) HandleIoFailure(stream, startedUtc, timeoutMs);
            return failureValue;
        }
        catch (ObjectDisposedException)
        {
            // Closed under the command (a Disconnect or a newer connect): that connection is gone already.
            AppLog.Warn($"FS-API {label}: the connection was closed while the command ran.");
            if (dropOnFailure) HandleIoFailure(stream, startedUtc, timeoutMs);
            return failureValue;
        }
        catch (Exception ex)
        {
            // Anything else (a fault in the reply's parsing): where the stream stands is unknown, so the connection goes.
            AppLog.Error($"FS-API {label} failed ({ex.GetType().Name}); dropping connection.", ex);
            if (dropOnFailure) HandleIoFailure(stream, startedUtc, timeoutMs);
            throw;
        }
        finally
        {
            _lastIoUtc = DateTime.UtcNow;
            _ioBusyUntilUtc = default;
            _ioLock.Release();
        }
    }

    // ---- Session keep-alive -------------------------------------------------------------------
    //
    // The instrument silently drops an IDLE FS-API session (log evidence: "remote RST / forcibly
    // closed by the instrument" surfacing only at app close, after long Factory Setup sessions
    // whose cal traffic rides the separate 4010 socket — port 4000 saw no commands for many
    // minutes). While connected, probe liveness (cmd 28) whenever the command socket has been
    // idle ~20 s: the session stays warm, and a silent drop becomes a prompt Error state the UI
    // reports honestly instead of a red light discovered minutes later. On firmware with the control
    // claim the probe is GetControl (v2 cmd 105), which keeps ControlState fresh; while this program
    // holds control it goes after 5 s idle: it renews the lease (30 s) and checks the claim is still
    // this program's.

    private System.Threading.Timer? _keepAlive;
    private DateTime _lastIoUtc;
    private int _keepAliveBusy;

    private void StartKeepAlive()
    {
        StopKeepAlive();
        _lastIoUtc = DateTime.UtcNow;
        // No captured execution context: the heartbeat must never inherit HandshakeOwner (it would skip that handshake's gate).
        using (ExecutionContext.SuppressFlow())
            _keepAlive = new System.Threading.Timer(_ => _ = KeepAliveAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private async Task KeepAliveAsync()
    {
        // A command in flight is activity for the instrument as well: never queue behind it.
        if (_state != FsConnectionState.Connected || _ioLock.CurrentCount == 0) return;
        bool held = _holdsControl;
        if (DateTime.UtcNow - _lastIoUtc < TimeSpan.FromSeconds(held ? 5 : 20)) return;
        if (Interlocked.Exchange(ref _keepAliveBusy, 1) == 1) return;
        try
        {
            if (ControlSupported) await ReadControlAsync(HeartbeatTimeoutMs, CancellationToken.None);
            else await CommunicationCheckAsync();
        }
        catch (Exception ex) { AppLog.Warn($"FS-API keep-alive failed: {ex.GetType().Name}: {ex.Message}"); }
        finally { Volatile.Write(ref _keepAliveBusy, 0); }
    }

    private void StopKeepAlive()
    {
        _keepAlive?.Dispose();
        _keepAlive = null;
    }

    private static async Task WriteCommandAsync(NetworkStream stream, byte id, byte[]? payload, CancellationToken token)
    {
        int len = 4 + (payload?.Length ?? 0);
        var buf = new byte[len];
        buf[0] = 3; buf[1] = 2; buf[2] = 1; buf[3] = id;
        if (payload is { Length: > 0 })
            Array.Copy(payload, 0, buf, 4, payload.Length);
        await stream.WriteAsync(buf, token);
        await stream.FlushAsync(token);
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, CancellationToken token)
    {
        var buf = new byte[count];
        await stream.ReadExactlyAsync(buf, token);
        return buf;
    }

    private static async Task<byte> ReadByteAsync(NetworkStream stream, CancellationToken token)
    {
        var b = await ReadExactAsync(stream, 1, token);
        return b[0];
    }

    private static async Task<int> ReadInt32Async(NetworkStream stream, CancellationToken token)
    {
        var b = await ReadExactAsync(stream, 4, token);
        return BitConverter.ToInt32(b, 0);
    }

    private static async Task<string> ReadStringAsync(NetworkStream stream, CancellationToken token)
    {
        int len = await ReadByteAsync(stream, token);
        if (len == 0) return string.Empty;
        var b = await ReadExactAsync(stream, len, token);
        return Encoding.ASCII.GetString(b);
    }

    /// <summary>
    /// The instrument closed this connection, during its handshake, before answering anything. Firmware 9.10 and later
    /// close a connection from any address but the claim holder's at once while that claim waits for its program to
    /// reconnect (up to its lease). Called before HandleIoFailure raises Error, whose handlers read what it sets.
    /// - This program's own claim on this instrument is waiting (its resume window is open): the instrument hands it back
    ///   only to the address that held it, so this computer's address has most likely changed. Say so, and leave
    ///   <see cref="ClaimRefusedUntil"/> unset: the resume attempts go on, and the first one after the claim frees takes
    ///   control afresh (a run the instrument kept going can then still be fetched).
    /// - Otherwise another computer's claim (or the instrument software restarting): say so, with the instrument's web
    ///   page as where to see who, and set <see cref="ClaimRefusedUntil"/> so the one retry after a refusal runs once that
    ///   wait can have ended.
    /// </summary>
    /// <param name="closed">The connection that closed: nothing to say when this program had closed it already (a Disconnect,
    /// a cancelled or a newer connect).</param>
    private void NoteClosedAtConnect(NetworkStream closed)
    {
        if (!ReferenceEquals(_stream, closed) || _anyReply || _handshakeDone.Task.IsCompleted
            || !ReferenceEquals(HandshakeOwner.Value, _handshakeDone)) return;
        if (ControlResumableUntil is not null)
        {
            LastConnectError = "The instrument closed the connection at once: it is still holding this program's control for " +
                "the network address this computer used before the connection dropped (did the network connection change?). " +
                $"It frees within about {LeaseSeconds} s; connecting then takes control again.";
            return;
        }
        LastConnectError = "The instrument closed the connection at once. Another computer is most likely in control of it, " +
            "waiting for its program to reconnect (with firmware 9.10 or later the instrument's web page shows which), or " +
            $"the instrument software is restarting. It becomes free within about {LeaseSeconds} s.";
        ClaimRefusedUntil = DateTime.UtcNow.AddSeconds(LeaseSeconds);
    }

    /// <param name="failed">The connection the failed command ran on: when a newer connect or a Disconnect has closed it
    /// already, its failure is nothing to the current one.</param>
    /// <param name="commandStartUtc">When the failed command was sent; with <paramref name="timeoutMs"/>, the latest the
    /// instrument may still be running it.</param>
    private void HandleIoFailure(NetworkStream failed, DateTime commandStartUtc, int timeoutMs)
    {
        if (!ReferenceEquals(_stream, failed))
        {
            AppLog.Info("FS-API: that connection was closed already (a Disconnect or a newer connect): not a drop.");
            return;
        }
        // The instrument keeps an orphaned claim for its lease, and a reconnect with this program's key resumes it. The
        // lease starts only once the instrument notices the loss, after the command in flight returns (this program's
        // timeouts exceed the instrument's own limits).
        if (_holdsControl) OpenResumeWindow(commandStartUtc.AddMilliseconds(timeoutMs));
        SetState(FsConnectionState.Error);
        DisposeSockets(abortive: true);
    }

    /// <summary>
    /// Discards any bytes still buffered on the command socket immediately AFTER a complete response was
    /// read. The FS-API is strictly request/response and commands are serialized by <see cref="_ioLock"/>,
    /// so between commands the buffer must be empty — anything here is leftover, e.g. an instrument/firmware
    /// that returns MORE than the expected length (such as a longer "Get Signal Parms Ex" variant). Left in
    /// place, those bytes would be misread as the NEXT command's response and desync the socket (which
    /// eventually drops the connection). Only already-available bytes are drained, so this never blocks.
    /// Only on <paramref name="stream"/>'s connection while it is still the current one.
    /// </summary>
    private void DrainCommandSocket(NetworkStream stream)
    {
        try
        {
            var cmd = _command;
            if (!ReferenceEquals(_stream, stream) || cmd is null || cmd.Available <= 0) return;

            var scratch = new byte[2048];
            int drained = 0;
            while (cmd.Available > 0 && drained < 65536)
            {
                int want = Math.Min(scratch.Length, cmd.Available);
                int n = stream.Read(scratch, 0, want);   // bytes are already buffered, so this returns at once
                if (n <= 0) break;
                drained += n;
            }
            if (drained > 0)
                AppLog.Warn($"FS-API: drained {drained} leftover/over-length byte(s) from the command socket to resync.");
        }
        catch { /* best-effort resync */ }
    }

    /// <summary>
    /// Reads and discards from the command socket until it stays QUIET for <paramref name="quietMs"/>
    /// (capped at <paramref name="maxWaitMs"/>), returning the byte count discarded. The per-command
    /// <see cref="DrainCommandSocket"/> only clears bytes ALREADY buffered — after an acquiring
    /// command like "Get Signal Parms" (cmd 31), an over-length response tail can still be in
    /// flight and would land mid-way through the NEXT command's reply, desyncing the socket until
    /// the connection drops. Call this between such a command and any mode change (e.g. before
    /// entering fast-mode dynamic for live alignment). Holds the io lock, so no command interleaves.
    /// </summary>
    public async Task<int> DrainCommandChannelAsync(int quietMs = 250, int maxWaitMs = 1000, CancellationToken ct = default)
    {
        if (_stream is null || _state != FsConnectionState.Connected) return 0;

        await _ioLock.WaitAsync(ct);
        try
        {
            int total = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long quietSince = 0;
            var scratch = new byte[2048];
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                var cmd = _command;
                var stream = _stream;
                if (cmd is null || stream is null) break;

                if (cmd.Available > 0)
                {
                    int want = Math.Min(scratch.Length, cmd.Available);
                    int n = stream.Read(scratch, 0, want);   // already buffered — returns at once
                    if (n <= 0) break;
                    total += n;
                    quietSince = sw.ElapsedMilliseconds;
                }
                else
                {
                    if (sw.ElapsedMilliseconds - quietSince >= quietMs) break;
                    await Task.Delay(50, ct);
                }
            }

            if (total > 0)
                AppLog.Warn($"FS-API: settle-drain discarded {total} late byte(s) from the command socket (over-length response tail).");
            return total;
        }
        catch (OperationCanceledException) { return 0; }
        catch { return 0; }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---- Async data socket (dynamic points) -----------------------------

    /// <summary>Reads streamed dynamic points from the already-connected 4001 socket until cancelled.</summary>
    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await SyncToHeaderAsync(stream, token)) break;

                int numParms = await ReadByteAsync(stream, token);
                var list = new List<FsParameter>(Math.Max(0, numParms));
                for (int i = 0; i < numParms; i++)
                {
                    string name = await ReadStringAsync(stream, token);
                    var valueBuf = await ReadExactAsync(stream, 4, token);
                    list.Add(new FsParameter(name, BitConverter.ToSingle(valueBuf, 0)));
                }

                try
                {
                    ParametersReceived?.Invoke(this, list);
                    DynamicPointReceived?.Invoke(this, new FsDynamicPoint(_dynamicIndex++, list));
                }
                catch (Exception ex)
                {
                    // Keep reading: an abandoned but open 4001 socket fills, the FS-1's blocking send() stalls the run,
                    // and Stop (cmd 21 waits for the run to end) never answers.
                    AppLog.Error("Dynamic point handler failed; point skipped", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown (disconnect / stop).
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Async data-socket listener ended: {ex.GetType().Name}: {ex.Message}");
        }

        if (!token.IsCancellationRequested)
        {
            DataStreamEndedUtc = DateTime.UtcNow;
            _ = ProbeCommandSocketAsync();
        }
    }

    /// <summary>The data stream ended without being closed here: ask on the command socket at once, so a dead session takes
    /// the drop path now, while a reconnect can still resume the claim and the run, not at the next command. A live one
    /// raises <see cref="DataStreamEnded"/>: the instrument cut only the stream (a stalled send), which can be reopened.</summary>
    private async Task ProbeCommandSocketAsync()
    {
        if (_state != FsConnectionState.Connected) return;
        bool alive;
        try
        {
            alive = ControlSupported
                ? await ReadControlAsync(HeartbeatTimeoutMs, CancellationToken.None) is not null
                : await CommunicationCheckAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"FS-API: checking the command socket failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        if (alive && _state == FsConnectionState.Connected) DataStreamEnded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Connects the async data socket (port 4001) with retry/backoff. The instrument can briefly
    /// refuse this port right after the command socket connects (e.g. while it releases a prior
    /// session's data socket on a quick app restart), so a single attempt is not reliable.
    /// </summary>
    private async Task<NetworkStream> ConnectAsyncDataSocketAsync(CancellationToken token)
    {
        // A couple of gentle attempts only, each bounded: the instrument can briefly refuse 4001 right after the command
        // socket connects, but we must not hammer it with rapid reconnects.
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                attemptCts.CancelAfter(DefaultTimeoutMs);
                // The address the command socket reached, not the name: a fresh mDNS lookup can come back without the
                // IPv4 address, and then every address tried is IPv6, which the FS-1 refuses (attempt 1 of each Real
                // Time start on 2026-11-19).
                if (_peer is { } peer) await client.ConnectAsync(peer, AsyncPort, attemptCts.Token);
                else await client.ConnectAsync(_host, AsyncPort, attemptCts.Token);
                _async = client;
                AppLog.Info($"Async data socket connected ({_peer?.ToString() ?? _host}:{AsyncPort}).");
                return client.GetStream();
            }
            catch (Exception ex) when ((ex is SocketException || ex is OperationCanceledException)
                                       && attempt < maxAttempts && !token.IsCancellationRequested)
            {
                client.Dispose();
                string why = ex is SocketException se ? se.SocketErrorCode.ToString() : "no answer";
                AppLog.Warn($"Async data socket not ready on {_peer?.ToString() ?? _host}:{AsyncPort} (attempt {attempt}/{maxAttempts}: {why}); retrying in 1500 ms...");
                await Task.Delay(1500, token);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    private static readonly byte[] AsyncHeader = { 3, 2, 1, 99 };

    /// <summary>Reads until the 3,2,1,99 async frame header is found.</summary>
    private static async Task<bool> SyncToHeaderAsync(NetworkStream stream, CancellationToken token)
    {
        int matched = 0;
        var one = new byte[1];
        while (!token.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(one, token);
            if (one[0] == AsyncHeader[matched])
            {
                matched++;
                if (matched == 4) return true;
            }
            else
            {
                matched = one[0] == AsyncHeader[0] ? 1 : 0;
            }
        }

        return false;
    }

    /// <param name="abortive">After a failure: reset the sockets (RST), so the instrument drops its side at once instead of
    /// waiting out a half-closed connection. A normal Disconnect or Stop closes gracefully.</param>
    private void DisposeSockets(bool abortive = false)
    {
        _api2Info = null;   // re-detected on the next connect
        _peer = null;
        _controlState = null;
        _controlSettled = false;
        // The fields go before the sockets close: a command still running here (its caller stopped waiting) fails at the
        // close, and must find its connection gone (HandleIoFailure), not report a drop of one closed on purpose.
        var stream = _stream;
        var command = _command;
        var data = _async;
        _stream = null;
        _command = null;
        _async = null;
        if (abortive)
        {
            SetAbortive(command);
            SetAbortive(data);
        }
        try { stream?.Dispose(); } catch { /* ignore */ }
        try { command?.Dispose(); } catch { /* ignore */ }
        try { data?.Dispose(); } catch { /* ignore */ }
        DisposeCalSocket();
        RemoveHolder();   // a closed connection holds nothing
        if (_holdsControl)
        {
            _holdsControl = false;
            Raise(() => ControlStateChanged?.Invoke(this, EventArgs.Empty), nameof(ControlStateChanged));
        }
    }

    private static void SetAbortive(TcpClient? client)
    {
        try { if (client?.Client is { } socket) socket.LingerState = new LingerOption(true, 0); }
        catch { /* already closed */ }
    }

    private void SetState(FsConnectionState state)
    {
        if (_state == state) return;
        _state = state;
        if (state == FsConnectionState.Connected) StartKeepAlive();
        else StopKeepAlive();
        Raise(() => ConnectionStateChanged?.Invoke(this, state), nameof(ConnectionStateChanged));
    }

    /// <summary>Raises an event so that a subscriber's exception (a UI handler on the wrong thread, say) is logged, not thrown
    /// into the teardown or the command that raised it: the sockets must still be closed after a failure.</summary>
    private static void Raise(Action raise, string what)
    {
        try { raise(); }
        catch (Exception ex) { AppLog.Error($"FS-API: a {what} handler threw", ex); }
    }
}
