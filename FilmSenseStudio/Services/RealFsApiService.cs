using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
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

    private TcpClient? _command;
    private NetworkStream? _stream;
    private TcpClient? _async;
    private CancellationTokenSource? _asyncCts;
    private Task? _asyncListenerTask;
    private string _host = "169.254.1.1";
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

    public event EventHandler<FsConnectionState>? ConnectionStateChanged;
    public event EventHandler<IReadOnlyList<FsParameter>>? ParametersReceived;
    public event EventHandler<FsDynamicPoint>? DynamicPointReceived;

    public async Task<bool> ConnectAsync(string host, int port = 4000, CancellationToken cancellationToken = default)
    {
        int epoch = Interlocked.Increment(ref _connectEpoch);
        await DisconnectAsync();
        _host = host;
        LastConnectError = null;
        SetState(FsConnectionState.Connecting);
        AppLog.Info($"Connecting to {host}:{port}...");

        try
        {
            _command = new TcpClient { NoDelay = true };
            EnableKeepAlive(_command.Client);   // detect a dead/half-open instrument in ~10 s, not the OS default ~2 h
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(DefaultTimeoutMs);
                await _command.ConnectAsync(host, port, connectCts.Token);
            }

            // Superseded while dialing (a newer ConnectAsync ran): its DisconnectAsync disposed our
            // client and the fields now belong to the newer attempt — walk away without touching them.
            if (epoch != _connectEpoch)
            {
                AppLog.Info($"Connect to {host}:{port} superseded by a newer connect — abandoning.");
                return false;
            }

            _stream = _command.GetStream();
            SetState(FsConnectionState.Connected);
            AppLog.Info($"Connected to {host}:{port}.");

            // Verify the link is actually live and clear any mode left over from a prior/abandoned
            // session. If the TCP socket opens but the instrument never answers a command, it is almost
            // certainly held by another FS-API client (only one is allowed) or wedged from a previous
            // session — report that clearly instead of letting the first real command drop the socket.
            if (!await HandshakeOnConnectAsync(cancellationToken))
            {
                LastConnectError = "Reached the instrument on the network, but it did not respond. It is " +
                    "probably in use by another connection (only one FS-API client is allowed) or wedged " +
                    "from a previous session — power-cycle it or wait, then press Connect again.";
                AppLog.Warn($"FS-API handshake to {host} failed after TCP connect — instrument not responding (held/wedged?).");
                if (epoch == _connectEpoch && _state == FsConnectionState.Connected) { SetState(FsConnectionState.Error); DisposeSockets(); }
                return false;
            }

            // The async data socket (port 4001) is opened on demand via StartDataStream(), only for
            // real dynamic measurements. Live alignment uses the command socket alone (Fast Mode →
            // Start Dynamic → Get Parms), so nothing competes with it on connect.
            return true;
        }
        catch (Exception ex)
        {
            if (epoch != _connectEpoch)
            {
                // A newer connect superseded us (typically by disposing our dialing socket). The
                // sockets/state belong to it now — reporting Error or disposing here would kill
                // ITS healthy session.
                AppLog.Info($"Connect to {host}:{port} superseded by a newer connect ({ex.GetType().Name}) — abandoning.");
                return false;
            }
            AppLog.Error($"Connect to {host}:{port} failed", ex);
            SetState(FsConnectionState.Error);
            DisposeSockets();
            return false;
        }
    }

    /// <summary>
    /// Post-connect handshake: probe that the instrument actually answers (a held/wedged unit accepts
    /// the TCP socket but never replies, so the read times out and <see cref="WithIoAsync"/> drops us to
    /// Error — we detect that via the resulting state, independent of any status byte), then best-effort
    /// clear any Dynamic/Continuous mode left over from a prior abandoned session so we start clean.
    /// </summary>
    private async Task<bool> HandshakeOnConnectAsync(CancellationToken ct)
    {
        await CommunicationCheckAsync(ct);                       // liveness probe (cmd 28)
        if (_state != FsConnectionState.Connected) return false; // no response -> held / wedged

        await StopDynamicAsync(ct);                              // clear leftover Dynamic / Fast-Mode state
        await StopContinuousAsync(ct);                           // clear leftover Continuous state
        if (_state == FsConnectionState.Connected) await DetectApi2Async(ct);   // FS-API v2 (firmware 9.x+)?
        return _state == FsConnectionState.Connected;            // a clear command may itself have dropped us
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
        await StopDataStreamAsync();
        DisposeSockets();
        SetState(FsConnectionState.Disconnected);
    }

    /// <summary>Opens the async data-stream socket (port 4001), fire-and-forget. Idempotent.</summary>
    public void StartDataStream() => _ = StartDataStreamAsync();

    /// <summary>
    /// Opens the async data socket (port 4001) and AWAITS the TCP connection, then starts the read loop.
    /// Awaiting matters: some FS firmware tears down the whole FS-API session if a 4001 client connects
    /// AFTER "Start Dynamic" (it forcibly closes 4001, then the command socket EOFs). So callers must open
    /// 4001 and wait for it to connect BEFORE sending Start Dynamic. Returns true once 4001 is connected
    /// (or already streaming); false if not connected / the data socket could not be opened.
    /// </summary>
    public async Task<bool> StartDataStreamAsync()
    {
        if (_asyncListenerTask is { IsCompleted: false }) return true;   // already streaming
        if (_state != FsConnectionState.Connected) return false;

        _asyncCts = new CancellationTokenSource();
        var token = _asyncCts.Token;
        NetworkStream stream;
        try
        {
            stream = await ConnectAsyncDataSocketAsync(token);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            AppLog.Warn($"Async data socket failed to open ({_host}:{AsyncPort}): {ex.GetType().Name}: {ex.Message}");
            return false;
        }

        _asyncListenerTask = Task.Run(() => ReadLoopAsync(stream, token), token);
        return true;
    }

    /// <summary>Closes the async data-stream socket (port 4001), fire-and-forget.</summary>
    public void StopDataStream() => _ = StopDataStreamAsync();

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
    public Task<bool> SetModelAsync(int modelIndex, CancellationToken ct = default) => SimpleAsync(12, new[] { (byte)modelIndex }, ct);
    public Task<bool> SetAcquisitionTimeAsync(float seconds, CancellationToken ct = default) => SimpleAsync(18, BitConverter.GetBytes(seconds), ct);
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

    public Task<bool> SetFastModeAsync(bool noDarkCorrection, int acqTimeIndex, int gainIndex, IReadOnlyList<int> wavelengthIndices, CancellationToken ct = default)
    {
        var wvls = wavelengthIndices ?? Array.Empty<int>();
        var payload = new byte[4 + wvls.Count];
        payload[0] = (byte)(noDarkCorrection ? 1 : 0);
        payload[1] = (byte)acqTimeIndex;
        payload[2] = (byte)gainIndex;
        payload[3] = (byte)wvls.Count;
        for (int i = 0; i < wvls.Count; i++)
            payload[4 + i] = (byte)wvls[i];
        return SimpleAsync(67, payload, ct);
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

    /// <summary>Legacy cal cmd 10 "Set LED": LED index 0..7 = only that LED on; 9 = dark state
    /// (used for dark/background captures); 10 = LEDs off / idle.</summary>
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

    /// <summary>Sends a sequence of raw cal-service frames over a SINGLE connection (open once,
    /// send + read each 1-byte ack, close once). Serialized by <see cref="_calLock"/>; the socket
    /// is always disposed on exit so the firmware is never left holding a session.</summary>
    private async Task<bool> CalBatchAsync(IReadOnlyList<(byte[] Frame, string What)> commands, CancellationToken ct)
    {
        await _calLock.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Math.Max(DefaultTimeoutMs, 2000 + commands.Count * 1000));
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
            // Let TcpClient resolve the host (getaddrinfo → mDNS for "*.local"), same as the FS-API
            // command socket. An earlier version pre-resolved via Dns.GetHostAddresses to pin IPv4,
            // but that path does NOT resolve mDNS ".local" reliably on Windows and added a slow DNS
            // round-trip to every connect — the main cause of the sluggish "Send to instrument".
            // One bounded retry absorbs a brief refusal while the firmware releases a prior session.
            for (int attempt = 0; ; attempt++)
            {
                var client = new TcpClient { NoDelay = true };
                try
                {
                    await client.ConnectAsync(_host, CalPort, ct);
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
    public Task<bool> SingleMeasurementAsync(CancellationToken ct = default) => SimpleAsync(13, null, ct, MeasurementTimeoutMs);
    public Task<bool> SingleMeasurementStartAsync(CancellationToken ct = default) => SimpleAsync(38, null, ct);
    public Task<bool> StartContinuousAsync(CancellationToken ct = default) => SimpleAsync(15, null, ct);
    public Task<bool> StopContinuousAsync(CancellationToken ct = default) => SimpleAsync(16, null, ct);
    public Task<bool> StartDynamicAsync(CancellationToken ct = default) { _dynamicIndex = 0; return SimpleAsync(17, null, ct); }
    public Task<bool> StopDynamicAsync(CancellationToken ct = default) => SimpleAsync(21, null, ct);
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
            if (leds is > 0 and <= 64) await ReadExactAsync(stream, leds * 7 * 8, token);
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
        var resp = await ExecAsync(31, null, 16, DefaultTimeoutMs, ct);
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
            var list = new List<FsModel>(Math.Max(0, count));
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

    public Task<byte[]?> SaveSingleMeasurementExternalAsync(CancellationToken ct = default) => ReadByteBlockAsync(44, ct);
    public Task<byte[]?> SaveDynamicMeasurementsExternalAsync(CancellationToken ct = default) => ReadByteBlockAsync(46, ct);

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

    private Task<byte[]?> ReadByteBlockAsync(byte id, CancellationToken ct)
    {
        return WithIoAsync(async (stream, token) =>
        {
            await WriteCommandAsync(stream, id, null, token);
            int count = await ReadInt32Async(stream, token);
            if (count <= 0) return (byte[]?)null;
            return await ReadExactAsync(stream, count, token);
        }, MeasurementTimeoutMs, ct, null, $"cmd {id} (block)");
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

    private async Task<T> WithIoAsync<T>(Func<NetworkStream, CancellationToken, Task<T>> op, int timeoutMs, CancellationToken ct, T failureValue, string label = "io")
    {
        if (_stream is null || _state != FsConnectionState.Connected)
        {
            AppLog.Warn($"FS-API {label} skipped: not connected (state={_state}).");
            return failureValue;
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            // Re-check under the lock: while this call waited, the command ahead of it may have failed and dropped the
            // connection (HandleIoFailure nulls the stream), which ran op on a null stream (NullReferenceException).
            var stream = _stream;
            if (stream is null || _state != FsConnectionState.Connected)
            {
                AppLog.Warn($"FS-API {label} skipped: the connection dropped while it waited (state={_state}).");
                return failureValue;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            var result = await op(stream, timeoutCts.Token);
            DrainCommandSocket();   // discard any leftover/over-length bytes so the next command starts clean
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout: the instrument accepted the command but never sent the (full) response in time.
            AppLog.Error($"FS-API {label} TIMED OUT after {timeoutMs} ms (instrument went silent mid-response); dropping connection.");
            HandleIoFailure();
            return failureValue;
        }
        catch (EndOfStreamException ex)
        {
            // The instrument GRACEFULLY closed the command socket (sent a FIN): our read hit end-of-stream.
            // This is the instrument ending the session on its side — NOT a timeout, NOT a network reset.
            // It is what an FS40 does shortly after Start Dynamic, so the cause is the command we just sent,
            // not the link. Logged distinctly so this is unmistakable in the diagnostics.
            AppLog.Error($"FS-API {label}: instrument GRACEFULLY CLOSED the command socket (FIN / end-of-stream) — it ended the session itself (not a timeout or network reset). Dropping connection.", ex);
            HandleIoFailure();
            return failureValue;
        }
        catch (IOException ex)
        {
            bool reset = ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset };
            string how = reset ? "remote RST / forcibly closed by the instrument" : ex.GetType().Name;
            AppLog.Error($"FS-API {label} IO error ({how}); dropping connection.", ex);
            HandleIoFailure();
            return failureValue;
        }
        catch (SocketException ex)
        {
            AppLog.Error($"FS-API {label} socket error ({ex.SocketErrorCode}); dropping connection.", ex);
            HandleIoFailure();
            return failureValue;
        }
        finally
        {
            _lastIoUtc = DateTime.UtcNow;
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
    // reports honestly instead of a red light discovered minutes later.

    private System.Threading.Timer? _keepAlive;
    private DateTime _lastIoUtc;

    private void StartKeepAlive()
    {
        StopKeepAlive();
        _lastIoUtc = DateTime.UtcNow;
        _keepAlive = new System.Threading.Timer(_ =>
        {
            if (_state != FsConnectionState.Connected) return;
            if (DateTime.UtcNow - _lastIoUtc < TimeSpan.FromSeconds(20)) return;
            _ = CommunicationCheckAsync();
        }, null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(10));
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

    private void HandleIoFailure()
    {
        SetState(FsConnectionState.Error);
        DisposeSockets();
    }

    /// <summary>
    /// Discards any bytes still buffered on the command socket immediately AFTER a complete response was
    /// read. The FS-API is strictly request/response and commands are serialized by <see cref="_ioLock"/>,
    /// so between commands the buffer must be empty — anything here is leftover, e.g. an instrument/firmware
    /// that returns MORE than the expected length (such as a longer "Get Signal Parms Ex" variant). Left in
    /// place, those bytes would be misread as the NEXT command's response and desync the socket (which
    /// eventually drops the connection). Only already-available bytes are drained, so this never blocks.
    /// </summary>
    private void DrainCommandSocket()
    {
        try
        {
            var cmd = _command;
            var stream = _stream;
            if (cmd is null || stream is null || cmd.Available <= 0) return;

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

                ParametersReceived?.Invoke(this, list);
                DynamicPointReceived?.Invoke(this, new FsDynamicPoint(_dynamicIndex++, list));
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
    }

    /// <summary>
    /// Connects the async data socket (port 4001) with retry/backoff. The instrument can briefly
    /// refuse this port right after the command socket connects (e.g. while it releases a prior
    /// session's data socket on a quick app restart), so a single attempt is not reliable.
    /// </summary>
    private async Task<NetworkStream> ConnectAsyncDataSocketAsync(CancellationToken token)
    {
        // A couple of gentle attempts only. The instrument can briefly refuse 4001 right after the
        // command socket connects; but the data socket is optional (live align also reads via the
        // command socket), so we must not hammer the instrument with rapid reconnects.
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(_host, AsyncPort, token);
                _async = client;
                AppLog.Info($"Async data socket connected ({_host}:{AsyncPort}).");
                return client.GetStream();
            }
            catch (SocketException ex) when (attempt < maxAttempts && !token.IsCancellationRequested)
            {
                AppLog.Warn($"Async data socket not ready on {_host}:{AsyncPort} (attempt {attempt}/{maxAttempts}: {ex.SocketErrorCode}); retrying in 1500 ms...");
                await Task.Delay(1500, token);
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

    private void DisposeSockets()
    {
        _api2Info = null;   // re-detected on the next connect
        try { _stream?.Dispose(); } catch { /* ignore */ }
        try { _command?.Dispose(); } catch { /* ignore */ }
        try { _async?.Dispose(); } catch { /* ignore */ }
        _stream = null;
        _command = null;
        _async = null;
        DisposeCalSocket();
    }

    private void SetState(FsConnectionState state)
    {
        if (_state == state) return;
        _state = state;
        if (state == FsConnectionState.Connected) StartKeepAlive();
        else StopKeepAlive();
        ConnectionStateChanged?.Invoke(this, state);
    }
}
