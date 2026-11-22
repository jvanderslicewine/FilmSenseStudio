using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FilmSenseStudio.Services;

// FS-API v2 client (firmware 9.x and later; wire format documented in the firmware's FsApi2.cpp):
//   request  3,2,1,cmd  u32 payloadLength  payload
//   response u8 status  u32 payloadLength  payload
// Little-endian; strings are u8 length + ASCII. Detected at connect: Get Version (cmd 27) first, and
// GetApiInfo (cmd 100) only on firmware new enough to have it, because older firmware drops the
// connection on any command it doesn't know. Every v2 call afterwards checks the command is listed
// in the instrument's API info, so nothing is sent that the firmware won't answer.
public sealed partial class RealFsApiService
{
    /// <summary>The first firmware with FS-API v2 reports at least this version (test builds: "9.00 JV Test").
    /// Update when the API ships in a release with a different number.</summary>
    private const double Api2MinimumVersion = 9.0;

    /// <summary>Homing, or a move that homes first, can take a couple of seconds.</summary>
    private const int MotorTimeoutMs = 20000;

    private volatile FsApiInfo? _api2Info;

    public FsApiInfo? Api2Info => _api2Info;

    /// <summary>True when a firmware version string ("9.00 JV Test", "4.03") is new enough for FS-API v2.</summary>
    internal static bool FirmwareHasApi2(string? version)
    {
        var m = Regex.Match(version ?? "", @"^\s*(\d+(?:\.\d+)?)");
        return m.Success
               && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
               && v >= Api2MinimumVersion;
    }

    /// <summary>Connect handshake: reads the firmware version and, on FS-API v2 firmware, its API info.</summary>
    private async Task DetectApi2Async(CancellationToken ct)
    {
        _api2Info = null;
        var version = await GetVersionAsync(ct);
        if (version is null || !FirmwareHasApi2(version.SoftwareVersion))
        {
            AppLog.Info($"FS-API v2 not available (firmware {version?.SoftwareVersion ?? "unknown"}).");
            return;
        }

        var (status, payload) = await V2Async(100, null, ct, DefaultTimeoutMs, requireListed: false);
        if (status != FsApiStatus.Ok)
        {
            AppLog.Warn($"FS-API v2: GetApiInfo returned {status} (firmware {version.SoftwareVersion}).");
            return;
        }
        try
        {
            var r = new V2Reader(payload);
            int api = r.U16();
            string firmware = r.Str(), serial = r.Str();
            uint caps = r.U32();
            int maxPayload = (int)r.U32();
            int gen2 = r.U8(), leds = r.U8(), np = r.U8();
            int n = r.U8();
            var cmds = new List<int>(n);
            for (int i = 0; i < n; i++) cmds.Add(r.U8());
            _api2Info = new FsApiInfo(api, firmware, serial, caps, maxPayload, gen2, leds, np, cmds);
            AppLog.Info($"FS-API v2 available: API {api}, firmware {firmware}, commands {string.Join(",", cmds)}, " +
                        $"polarizer motor {_api2Info.HasPolarizerMotor}, mapping stage {_api2Info.HasMappingStage}.");
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetApiInfo response too short; treating v2 as unavailable.", ex);
        }
    }

    public async Task<FsInstrumentState?> GetStateAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(101, null, ct);
        if (status != FsApiStatus.Ok) return null;
        try
        {
            var r = new V2Reader(payload);
            r.U16();   // state layout version
            var mode = (FsInstrumentMode)r.U8();
            var flags = (FsStateFlags)r.U8();
            float temperature = r.F32(), acqTime = r.F32();
            var polarizer = ReadPolarizer(r);
            int hwErrors = r.I32();
            string model = r.Str(), lastError = r.Str();
            return new FsInstrumentState(mode, flags, temperature, acqTime, polarizer, hwErrors, model, lastError);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetState response too short.", ex);
            return null;
        }
    }

    public async Task<bool?> AbortAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(102, null, ct);
        return status == FsApiStatus.Ok && payload.Length >= 1 ? payload[0] != 0 : null;
    }

    public async Task<FsApiResult<FsPolarizerState>> PolarizerHomeAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(130, null, ct, MotorTimeoutMs);
        if (payload.Length < 4) return new(status, null);
        var r = new V2Reader(payload);
        int homeResult = r.I32();
        if (homeResult != 0) AppLog.Warn($"FS-API v2: polarizer home error {homeResult}.");
        return new(status, TryReadPolarizer(r));
    }

    public async Task<FsApiResult<FsPolarizerState>> PolarizerMoveToAsync(float angleDeg, CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(131, BitConverter.GetBytes(angleDeg), ct, MotorTimeoutMs);
        return new(status, payload.Length == 0 ? null : TryReadPolarizer(new V2Reader(payload)));
    }

    public async Task<FsPolarizerState?> GetPolarizerAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(132, null, ct);
        if (status != FsApiStatus.Ok) return null;
        var r = new V2Reader(payload);
        var state = TryReadPolarizer(r);
        // 9.09: whether it is still where the last alignment homed it (the next alignment then leaves it there).
        return state is not null && r.HasMore ? state with { AtAlignPosition = r.U8() != 0 } : state;
    }

    public async Task<FsApiStatus> StartAlignAsync(CancellationToken ct = default)
        => (await V2Async(140, null, ct)).Status;

    /// <summary>Waits for the instrument's current alignment measurement to finish (up to ~3 s).</summary>
    public async Task<FsApiStatus> StopAlignAsync(CancellationToken ct = default)
        => (await V2Async(141, null, ct, MotorTimeoutMs)).Status;

    public async Task<FsAlignReading?> GetAlignAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(142, null, ct);
        if (status != FsApiStatus.Ok) return null;
        try
        {
            var r = new V2Reader(payload);
            bool aligning = r.U8() != 0;
            uint seq = r.U32();
            float x = r.F32(), y = r.F32(), intensity = r.F32(), fx = r.F32(), fy = r.F32(), temp = r.F32();
            int result = r.U8();
            float[]? leds = null;
            if (r.HasMore)   // 9.08: each LED's intensity
            {
                leds = new float[r.U8()];
                for (int i = 0; i < leds.Length; i++) leds[i] = r.F32();
            }
            return new FsAlignReading(aligning, seq, x, y, intensity, fx, fy, temp, result, leds);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetAlign response too short.", ex);
            return null;
        }
    }

    /// <summary>Runs the check measurement inline (and a stage auto-align on mapping units), so allow time.</summary>
    public async Task<FsApiResult<FsSystemCalStart>> StartSystemCalibrationAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(150, null, ct, MeasurementTimeoutMs);
        if (status != FsApiStatus.Ok) return new(status, null);
        try
        {
            var r = new V2Reader(payload);
            int result = r.I32();
            string message = r.Str();
            return new(status, new FsSystemCalStart(result, message, r.F32(), r.F32(), r.F32()));
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: StartSystemCal response too short.", ex);
            return new(FsApiStatus.CommFailure, null);
        }
    }

    public async Task<FsSystemCalStatus?> GetSystemCalibrationAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(151, null, ct);
        if (status != FsApiStatus.Ok) return null;
        try
        {
            var r = new V2Reader(payload);
            var state = (FsSystemCalState)r.U8();
            int step = r.I32();
            int positions = r.U8();
            string stepText = r.Str(), system = r.Str16(), offSample = r.Str16();
            // Full-precision RMSEs: appended in firmware 9.01 (-1 = not fitted).
            float? sysFd = r.HasMore ? FitDiffOrNull(r.F32()) : null;
            float? offFd = r.HasMore ? FitDiffOrNull(r.F32()) : null;
            return new FsSystemCalStatus(state, step, positions, stepText, system, offSample, sysFd, offFd);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetSystemCal response too short.", ex);
            return null;
        }
    }

    public async Task<FsApiStatus> StartStraightThroughCalibrationAsync(CancellationToken ct = default)
        => (await V2Async(155, null, ct)).Status;

    public async Task<bool?> StraightThroughCalibrationNextAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(156, null, ct);
        return status == FsApiStatus.Ok && payload.Length > 0 ? payload[0] != 0 : null;
    }

    public async Task<FsStraightThroughCalStatus?> GetStraightThroughCalibrationAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(157, null, ct);
        if (status != FsApiStatus.Ok) return null;
        try
        {
            var r = new V2Reader(payload);
            var state = (FsSystemCalState)r.U8();
            int step = r.I32();
            int positions = r.U8();
            bool waiting = r.U8() != 0;
            string stepText = r.Str(), result = r.Str16();
            float? fitDiff = FitDiffOrNull(r.F32());
            int overloads = r.I32();
            float x = r.F32(), y = r.F32(), tol = r.F32();
            int n = r.U8();
            var perWvl = new float[n];
            for (int i = 0; i < n; i++) perWvl[i] = r.F32();
            return new FsStraightThroughCalStatus(state, step, positions, waiting, stepText, result, fitDiff,
                overloads, x, y, tol, perWvl);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetSTCal response too short.", ex);
            return null;
        }
    }

    // ---- Mapping stage (firmware 9.02+). Each reply comes when the motion is done; homing an R-theta stage first
    // can take tens of seconds, and a timeout drops the connection, so these allow generously. ----

    private const int StageTimeoutMs = 120000;

    public async Task<FsStageState?> GetStageAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(137, null, ct);
        return status == FsApiStatus.Ok ? TryReadStage(new V2Reader(payload)) : null;
    }

    public async Task<FsApiResult<FsStageState>> StageMoveToAsync(float x, float y, CancellationToken ct = default)
    {
        var body = new byte[8];
        BitConverter.GetBytes(x).CopyTo(body, 0);
        BitConverter.GetBytes(y).CopyTo(body, 4);
        var (status, payload) = await V2Async(135, body, ct, StageTimeoutMs);
        return new(status, payload.Length == 0 ? null : TryReadStage(new V2Reader(payload)));
    }

    public async Task<FsApiResult<FsStageState>> StageMoveZAsync(float z, CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(136, BitConverter.GetBytes(z), ct, StageTimeoutMs);
        return new(status, payload.Length == 0 ? null : TryReadStage(new V2Reader(payload)));
    }

    public async Task<FsApiResult<FsStageState>> StageHomeAsync(FsStageHome what, CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(138, new[] { (byte)what }, ct, StageTimeoutMs);
        if (payload.Length < 4) return new(status, null);
        var r = new V2Reader(payload);
        int result = r.I32();
        if (result != 0) AppLog.Warn($"FS-API v2: stage {what} result {result} (1 XY home, 2 move, 3 Z home failed).");
        return new(status, TryReadStage(r));
    }

    // A search for the signal steps through the whole Z range, one measurement per step.
    private const int AlignSearchTimeoutMs = 300000;

    public async Task<FsApiResult<FsStageAlignResult>> StageAutoAlignAsync(bool fromNominal, bool searchIfNoSignal = false, CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(139, new[] { (byte)(fromNominal ? 1 : 0), (byte)(searchIfNoSignal ? 1 : 0) }, ct,
            searchIfNoSignal ? AlignSearchTimeoutMs : StageTimeoutMs);
        if (payload.Length < 12) return new(status, null);
        var r = new V2Reader(payload);
        int result = r.I32();
        float alignY = r.F32(), intensity = r.F32();
        var stage = TryReadStage(r);
        int search = stage != null && r.HasMore ? r.U8() : 0;   // 9.04: 1 searched; 9.05: 2 searched, a Z move failed, Z homed
        return new(status, new FsStageAlignResult(result, alignY, intensity, stage, search >= 1, search == 2));
    }

    public async Task<int?> ZoneAverageAsync(int? set = null, CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(133, set is int m ? new[] { (byte)m } : null, ct);
        if (status != FsApiStatus.Ok || payload.Length < 1) return null;
        _zoneAverage = payload[0];   // for the measurement timeouts
        return payload[0];
    }

    // ---- Control claim (firmware 9.10): 103 ClaimControl, 104 ReleaseControl, 105 GetControl ----

    /// <summary>"ClaimControl" (cmd 103) with this program's key; claimed or resumed, this program holds control. Null when
    /// the request failed (a wire failure has dropped the connection) or the answer is unusable.</summary>
    private async Task<FsClaimResult?> ClaimAsync(CancellationToken ct)
    {
        byte[] name = Encoding.ASCII.GetBytes(ClientName ?? "");
        int n = Math.Min(name.Length, 63);   // the instrument keeps 63 printable characters
        var body = new byte[20 + n];         // u8 flags (0), u16 lease, key[16], str name
        BitConverter.GetBytes((ushort)LeaseSeconds).CopyTo(body, 1);
        Key.CopyTo(body, 3);
        body[19] = (byte)n;
        Array.Copy(name, 0, body, 20, n);
        // A fresh claim can take ~5 s on the instrument: up to 3 s stopping a web-started Align loop, then up to 2 s for
        // a blocked 4001 send to give up its lock. A timeout here would drop the connection.
        var (status, payload) = await V2Async(103, body, ct, ClaimTimeoutMs);
        if (status != FsApiStatus.Ok) return null;

        FsClaimResult claim;
        try
        {
            var r = new V2Reader(payload);
            claim = new FsClaimResult((FsClaimOutcome)r.U8(), r.U16(), r.U32(), r.U32(), r.U32(), r.Str(), r.Str(), r.U32());
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: ClaimControl response too short.", ex);
            return null;
        }
        if (claim.Result == FsClaimOutcome.Refused)
        {
            // Another key holds it, so nothing of this key's is left there to resume.
            EndClaimIdentity();
            AppLog.Warn($"FS-API: control refused: {claim.HolderName} ({claim.HolderAddress}) holds it, free in {claim.MsUntilFree} ms.");
            return claim;
        }
        if (claim.Result is not (FsClaimOutcome.Claimed or FsClaimOutcome.Resumed))
        {
            AppLog.Warn($"FS-API: ClaimControl answered {(int)claim.Result}; treated as no claim.");
            return null;
        }
        _bootId = claim.BootId;
        _leaseSeconds = claim.LeaseSeconds > 0 ? claim.LeaseSeconds : LeaseSeconds;
        _holdsControl = true;
        AddHolder();           // no other connect in this process renews the key meanwhile
        CloseResumeWindow();   // claimed or resumed: nothing left to resume
        AppLog.Info($"FS-API: control {(claim.Result == FsClaimOutcome.Resumed ? "resumed" : "claimed")} " +
                    $"(lease {claim.LeaseSeconds} s, epoch {claim.Epoch}, instrument software up {claim.UptimeSeconds} s).");
        return claim;
    }

    public Task<FsControlState?> GetControlStateAsync(CancellationToken ct = default) => ReadControlAsync(DefaultTimeoutMs, ct);

    /// <summary>"GetControl" (cmd 105); while this program holds control, also the heartbeat's checks.</summary>
    private async Task<FsControlState?> ReadControlAsync(int timeoutMs, CancellationToken ct)
    {
        var (status, payload) = await V2Async(105, null, ct, timeoutMs);
        if (status != FsApiStatus.Ok) return null;
        FsControlState s;
        try
        {
            var r = new V2Reader(payload);
            s = new FsControlState((FsClaimState)r.U8(), r.U8() != 0, r.U16(), r.U32(), r.U32(), r.Str(), r.Str(),
                r.U32(), r.U32(), r.U16(), r.Str());
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetControl response too short.", ex);
            return null;
        }
        _controlState = s;
        if (_holdsControl) await CheckControlAsync(s, ct);
        return s;
    }

    private async Task CheckControlAsync(FsControlState s, CancellationToken ct)
    {
        if (_bootId is uint boot && s.BootId != boot)
        {
            LoseControl("the instrument software restarted");   // a reconnect claims it again
            RaiseRestarted(s);
            return;
        }
        if (s.YouAreOwner) return;
        // The claim lapsed (this program was silent past the lease): claim it again, once.
        var claim = await ClaimAsync(ct);
        if (claim is not { Result: FsClaimOutcome.Claimed or FsClaimOutcome.Resumed })
            LoseControl(claim is null ? "the claim wasn't answered" : $"{claim.HolderName} ({claim.HolderAddress}) holds it");
    }

    private void LoseControl(string why)
    {
        if (!_holdsControl) return;
        _holdsControl = false;
        RemoveHolder();
        EndClaimIdentity();
        AppLog.Warn($"FS-API: control lost ({why}).");
        ControlStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseRestarted(FsControlState? s)
    {
        string text = "The instrument software restarted" + (s is { StartsSinceBoot: > 1 } ? $" (start {s.StartsSinceBoot} since power-up)" : "")
                      + "." + (string.IsNullOrEmpty(s?.LastCrash) ? "" : $" Previous run crashed: {s.LastCrash}");
        AppLog.Warn("FS-API: " + text);
        InstrumentRestarted?.Invoke(this, text);
    }

    public Task ReleaseControlAsync() => ReleaseAsync(closing: false);

    /// <summary>"ReleaseControl" (cmd 104), best-effort, 1 s for the answer, while this connection holds control: the key is
    /// then renewed even when the release can't be sent. Without control (after a drop) nothing is released and the key is
    /// kept, so this program's next connect within the lease resumes the orphaned claim.</summary>
    /// <param name="closing">The connection closes next: wait at most 1 s for a command in flight (then skip the release;
    /// the instrument waits out the lease), and a failure isn't a drop. Otherwise the release waits its turn like any
    /// command (skipping it would leave the claim held, renewed by every later command) and ControlState is read again.</param>
    private async Task ReleaseAsync(bool closing)
    {
        byte[] key = Key;
        bool held = _holdsControl;
        _holdsControl = false;   // first: a failure below mustn't open a resume window
        RemoveHolder();
        // Without control there is nothing to release. The key stays: after a drop it resumes the orphaned claim, and it may
        // be another connection's in this process (an SDK program that reconnected, then disposed the lost Instrument).
        if (!held) return;
        EndClaimIdentity();
        var (status, payload) = await V2Async(104, key, CancellationToken.None, ReleaseTimeoutMs, dropOnFailure: !closing,
            lockWaitMs: closing ? ReleaseTimeoutMs : Timeout.Infinite);
        AppLog.Info(status == FsApiStatus.Ok && payload.Length >= 1 && payload[0] == 1
            ? "FS-API: control released."
            : $"FS-API: control release not confirmed ({status}).");
        if (!closing && _state == FsConnectionState.Connected) await ReadControlAsync(DefaultTimeoutMs, CancellationToken.None);
        ControlStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<FsApiStatus> UploadToInstrumentAsync(IReadOnlyList<(string Name, byte[] Data)> files, FsUploadMode mode,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (files.Count == 0) return FsApiStatus.BadArgument;
        long total = Math.Max(1, files.Sum(f => (long)f.Data.Length)), sent = 0;
        // A piece is the instrument's largest payload less its offset field (and some room).
        int piece = Math.Max(4096, (_api2Info?.MaxPayload ?? 65536) - 64);
        var none = CancellationToken.None;   // never cancel a command mid-reply: that would desynchronize the socket
        for (int k = 0; k < files.Count; k++)
        {
            var (name, data) = files[k];
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            if (nameBytes.Length is 0 or > 255) return FsApiStatus.BadArgument;
            var begin = new byte[6 + nameBytes.Length];
            begin[0] = (byte)(k == 0 ? 1 : 0);   // the first file starts a new batch
            BitConverter.GetBytes((uint)data.Length).CopyTo(begin, 1);
            begin[5] = (byte)nameBytes.Length;
            nameBytes.CopyTo(begin, 6);
            var (status, _) = await V2Async(160, begin, none);
            if (status != FsApiStatus.Ok) return status;

            for (int off = 0; off < data.Length; off += piece)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(piece, data.Length - off);
                var chunk = new byte[4 + n];
                BitConverter.GetBytes((uint)off).CopyTo(chunk, 0);
                Buffer.BlockCopy(data, off, chunk, 4, n);
                (status, _) = await V2Async(161, chunk, none);
                if (status != FsApiStatus.Ok) return status;
                sent += n;
                progress?.Report((double)sent / total);
            }
            (status, _) = await V2Async(162, BitConverter.GetBytes(Crc32(data)), none);
            if (status != FsApiStatus.Ok) return status;
        }
        ct.ThrowIfCancellationRequested();
        var (applied, _) = await V2Async(163, new[] { (byte)mode }, none);
        return applied;
    }

    public async Task<FsUploadState?> GetUploadStateAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(164, null, ct);
        if (status != FsApiStatus.Ok || payload.Length < 8) return null;
        var r = new V2Reader(payload);
        return new FsUploadState(r.U8() != 0, r.U8() != 0, r.U8(), r.U8(), r.U32());
    }

    /// <summary>CRC-32 (IEEE, as zip uses), the firmware's check on each uploaded file.</summary>
    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
        }
        return ~crc;
    }

    public async Task<FsSignals?> GetLastSignalsAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(143, null, ct);
        if (status != FsApiStatus.Ok) return null;
        try
        {
            var r = new V2Reader(payload);
            return new FsSignals(r.F32(), r.F32(), r.F32(), r.F32(), r.F32(), r.F32(), r.F32(), r.F32());
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetLastSignals response too short.", ex);
            return null;
        }
    }

    private static FsStageState? TryReadStage(V2Reader r)
    {
        try
        {
            var type = (FsStageType)r.U8();
            bool homed = r.U8() != 0;
            float x = r.F32(), y = r.F32(), z = r.F32();
            float xMin = r.F32(), xMax = r.F32(), yMin = r.F32(), yMax = r.F32(), zMin = r.F32(), zMax = r.F32();
            float loadX = r.F32(), loadY = r.F32(), nominalZ = r.F32();
            int alignMode = r.U8();
            return new FsStageState(type, homed, x, y, z, xMin, xMax, yMin, yMax, zMin, zMax, loadX, loadY, nominalZ, alignMode);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: stage block too short.", ex);
            return null;
        }
    }

    private static float? FitDiffOrNull(float v) => v >= 0 && float.IsFinite(v) ? v : null;

    private static FsPolarizerState ReadPolarizer(V2Reader r)
    {
        float angle = r.F32();
        int pos = r.U8();
        bool homed = r.U8() != 0;
        return new FsPolarizerState(angle, pos <= 1 ? (FsPolarizerPosition)pos : FsPolarizerPosition.Elsewhere, homed,
                                    r.F32(), r.F32(), r.F32());
    }

    private static FsPolarizerState? TryReadPolarizer(V2Reader r)
    {
        try { return ReadPolarizer(r); }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: polarizer state too short.", ex);
            return null;
        }
    }

    /// <summary>
    /// One FS-API v2 command. Sends nothing (NotAvailable) unless the instrument's API info lists the
    /// command; <paramref name="requireListed"/> is false only for GetApiInfo itself. Wire failures come
    /// back as CommFailure (the shared I/O path has already dropped the connection).
    /// </summary>
    private async Task<(FsApiStatus Status, byte[] Payload)> V2Async(byte cmd, byte[]? payload, CancellationToken ct,
        int timeoutMs = DefaultTimeoutMs, bool requireListed = true, bool dropOnFailure = true, int lockWaitMs = Timeout.Infinite)
    {
        if (requireListed && _api2Info?.Supports(cmd) != true)
            return (FsApiStatus.NotAvailable, Array.Empty<byte>());

        return await WithIoAsync(async (stream, token) =>
        {
            var body = payload ?? Array.Empty<byte>();
            var frame = new byte[8 + body.Length];
            frame[0] = 3; frame[1] = 2; frame[2] = 1; frame[3] = cmd;
            BitConverter.GetBytes(body.Length).CopyTo(frame, 4);
            body.CopyTo(frame, 8);
            await stream.WriteAsync(frame, token);
            await stream.FlushAsync(token);

            var header = await ReadExactAsync(stream, 5, token);
            int len = BitConverter.ToInt32(header, 1);
            if (len < 0 || len > 1_000_000)
                throw new IOException($"FS-API v2 cmd {cmd}: implausible response length {len}.");
            var response = len > 0 ? await ReadExactAsync(stream, len, token) : Array.Empty<byte>();
            var status = (FsApiStatus)header[0];
            if (status != FsApiStatus.Ok) AppLog.Warn($"FS-API v2 cmd {cmd} returned {status}.");
            return (status, response);
        }, timeoutMs, ct, (FsApiStatus.CommFailure, Array.Empty<byte>()), $"v2 cmd {cmd}", dropOnFailure, lockWaitMs);
    }

    /// <summary>Little-endian reader for v2 payloads; throws EndOfStreamException when a payload is short.</summary>
    private sealed class V2Reader
    {
        private readonly BinaryReader _r;
        public V2Reader(byte[] payload) => _r = new BinaryReader(new MemoryStream(payload));
        /// <summary>True while unread bytes remain (fields appended by newer firmware).</summary>
        public bool HasMore => _r.BaseStream.Position < _r.BaseStream.Length;
        public int U8() => _r.ReadByte();
        public int U16() => _r.ReadUInt16();
        public uint U32() => _r.ReadUInt32();
        public int I32() => _r.ReadInt32();
        public float F32() => _r.ReadSingle();
        public string Str() => Text(_r.ReadByte());
        public string Str16() => Text(_r.ReadUInt16());
        private string Text(int n)
        {
            var b = _r.ReadBytes(n);
            if (b.Length < n) throw new EndOfStreamException();
            return Encoding.ASCII.GetString(b);
        }
    }
}
