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
                        $"polarizer motor {_api2Info.HasPolarizerMotor}, mapping stage {_api2Info.HasMappingStage}, " +
                        $"source waveplate {_api2Info.HasSourceWaveplate}, plate-mode model {_api2Info.HasPlateModeModel}.");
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

    // 9.17's cmd 140 first waits for a loop told to stop (an Abort just before) to finish its measurement: up to AlignTime
    // + 3 s, then up to 1 s for the worker. A timeout drops the connection.
    private const int StartAlignTimeoutMs = 15000;

    public async Task<FsApiStatus> StartAlignAsync(CancellationToken ct = default)
        => (await V2Async(140, null, ct, StartAlignTimeoutMs)).Status;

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
            float? angle = r.HasMore ? r.F32() : null;   // 9.25: this reading's angle of incidence
            return new FsAlignReading(aligning, seq, x, y, intensity, fx, fy, temp, result, leds, angle);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetAlign response too short.", ex);
            return null;
        }
    }

    /// <summary>Runs the check measurement inline (and a stage auto-align on mapping units), so allow time.</summary>
    public async Task<FsApiResult<FsSystemCalStart>> StartSystemCalibrationAsync(bool thermalOxideReference = false, CancellationToken ct = default)
    {
        // The reference sample (firmware 9.26): one byte, 1 = the thermal oxide. None for the native oxide, as before.
        var (status, payload) = await V2Async(150, thermalOxideReference ? new byte[] { 1 } : null, ct, MeasurementTimeoutMs);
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
        return status == FsApiStatus.Ok ? ParseSystemCal(payload) : null;
    }

    /// <summary>The "GetSystemCal" (cmd 151) reply; null when it is too short. Appended: 9.01 f32 sysCalFitDiff, f32
    /// offSampleFitDiff; 9.16 u8 plateMode (the calibration is made with the source waveplate) [, u16 step, u16 steps: its
    /// acquisitions].</summary>
    internal static FsSystemCalStatus? ParseSystemCal(byte[] payload)
    {
        var r = new V2Reader(payload);
        FsSystemCalStatus st;
        try
        {
            var state = (FsSystemCalState)r.U8();
            int step = r.I32();
            int positions = r.U8();
            string stepText = r.Str(), system = r.Str16(), offSample = r.Str16();
            // Full-precision RMSEs: appended in firmware 9.01 (-1 = not fitted).
            float? sysFd = r.HasMore ? FitDiffOrNull(r.F32()) : null;
            float? offFd = r.HasMore ? FitDiffOrNull(r.F32()) : null;
            st = new FsSystemCalStatus(state, step, positions, stepText, system, offSample, sysFd, offFd);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetSystemCal response too short.", ex);
            return null;
        }
        if (!r.HasMore) return st;
        try
        {
            st = st with { PlateMode = r.U8() != 0 };
            if (!r.HasMore) return st;
            int done = r.U16(), all = r.U16();
            return st with { PlateStep = done, PlateSteps = all };
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetSystemCal's plate-mode part is too short; its progress is left out.", ex);
            return st;
        }
    }

    public async Task<FsApiStatus> StartStraightThroughCalibrationAsync(CancellationToken ct = default)
        => (await V2Async(155, null, ct)).Status;

    /// <summary>"StartSTCal" mode 1 (cmd 155: u8 mode, f32 seconds per position). Sent only to firmware that reports the source
    /// waveplate (cmd 100 bit 5, 9.15): older firmware takes cmd 155 without a payload and would start the standard
    /// calibration, waiting for the waveplate knob. A refusal's payload, when it is one string, is returned as the reason.</summary>
    public async Task<FsApiResult<string>> StartWaveplateCalibrationAsync(double secondsPerPosition = 0, CancellationToken ct = default)
    {
        if (_api2Info is not { HasSourceWaveplate: true }) return new(FsApiStatus.NotAvailable, null);
        // The reply comes once the calibration's worker is started (after stopping an alignment loop: up to ~3 s).
        var (status, payload) = await V2Async(155, WaveplateCalibrationRequest(secondsPerPosition), ct, MotorTimeoutMs);
        return new(status, status == FsApiStatus.Ok ? null : ReasonText(payload));
    }

    /// <summary>cmd 155's mode-1 payload: u8 mode (1), f32 seconds per position (0 = the standard time).</summary>
    internal static byte[] WaveplateCalibrationRequest(double secondsPerPosition)
    {
        var body = new byte[5];
        body[0] = 1;
        BitConverter.GetBytes((float)(secondsPerPosition > 0 && double.IsFinite(secondsPerPosition) ? secondsPerPosition : 0)).CopyTo(body, 1);
        return body;
    }

    public async Task<bool?> StraightThroughCalibrationNextAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(156, null, ct);
        return status == FsApiStatus.Ok && payload.Length > 0 ? payload[0] != 0 : null;
    }

    public async Task<FsStraightThroughCalStatus?> GetStraightThroughCalibrationAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(157, null, ct);
        return status == FsApiStatus.Ok ? ParseStraightThroughCal(payload) : null;
    }

    /// <summary>The "GetSTCal" (cmd 157) reply; null when it is too short. Firmware 9.15 appends the source waveplate part
    /// (<see cref="FsWaveplateCalibration"/>): u8 mode, u16 step, u16 steps, u8 K, f32 fitDiff, u8 passed, u8 nLed, per LED
    /// f32 retardance, f32 axis, f32 diattenuation, f32 rho; per orientation i32 units, f32 azimuth; u8 bestA, u8 bestB,
    /// f32 bestCond.</summary>
    internal static FsStraightThroughCalStatus? ParseStraightThroughCal(byte[] payload)
    {
        var r = new V2Reader(payload);
        FsStraightThroughCalStatus st;
        try
        {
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
            st = new FsStraightThroughCalStatus(state, step, positions, waiting, stepText, result, fitDiff,
                overloads, x, y, tol, perWvl);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetSTCal response too short.", ex);
            return null;
        }
        if (!r.HasMore) return st;
        try
        {
            int mode = r.U8(), step = r.U16(), steps = r.U16(), k = r.U8();
            float fitDiff = r.F32();
            bool passed = r.U8() != 0;
            int nLed = r.U8();
            var leds = new List<FsWaveplateCalibrationLed>(nLed);
            for (int m = 0; m < nLed; m++) leds.Add(new FsWaveplateCalibrationLed(r.F32(), r.F32(), r.F32(), r.F32()));
            var orientations = new List<FsWaveplateOrientation>(k);
            for (int i = 0; i < k; i++) orientations.Add(new FsWaveplateOrientation(r.I32(), r.F32()));
            int a = r.U8(), b = r.U8();
            float cond = r.F32();
            return st with { Waveplate = new FsWaveplateCalibration(mode, step, steps, k, fitDiff, passed, leds, orientations, a, b, cond) };
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetSTCal's source waveplate part is too short; ignored.", ex);
            return st;
        }
    }

    public async Task<FsApiStatus> StartMuellerAsync(double secondsPerPosition, CancellationToken ct = default)
        => (await V2Async(170, BitConverter.GetBytes((float)secondsPerPosition), ct)).Status;

    /// <summary>"StartMueller" as a source waveplate run (cmd 170: f32 seconds, u8 flags (bit 0 = plate run, bit 1 = the
    /// reflection frame), u8 polMask, u8 orientMask; 0 = the instrument's defaults: polarizer positions j = 1, 3, 5, 7 at the
    /// calibration's best orientation pair). Sent only to firmware that reports the source waveplate (cmd 100 bit 5, 9.15), and
    /// with <paramref name="reflection"/> only to firmware with the plate-mode model (bit 6, 9.16; else NotAvailable, nothing
    /// sent). A refusal's payload, when it is one string, is returned as the reason.</summary>
    public async Task<FsApiResult<string>> StartMuellerPlateRunAsync(double secondsPerPosition, int polarizerMask = 0,
        int orientationMask = 0, bool reflection = false, CancellationToken ct = default)
    {
        if (_api2Info is not { HasSourceWaveplate: true } info || (reflection && !info.HasPlateModeModel)) return new(FsApiStatus.NotAvailable, null);
        var (status, payload) = await V2Async(170, MuellerPlateRunRequest(secondsPerPosition, polarizerMask, orientationMask, reflection),
            ct, MotorTimeoutMs);
        return new(status, status == FsApiStatus.Ok ? null : ReasonText(payload));
    }

    /// <summary>cmd 170's plate-run payload: f32 seconds, u8 flags (bit 0 = plate run; bit 1 = the reflection frame, firmware
    /// 9.16: the incident and detected states turned into the sample's frame by the System Calibration made with the source
    /// waveplate), u8 polMask, u8 orientMask.</summary>
    internal static byte[] MuellerPlateRunRequest(double secondsPerPosition, int polarizerMask, int orientationMask, bool reflection = false)
    {
        var body = new byte[7];
        BitConverter.GetBytes((float)secondsPerPosition).CopyTo(body, 0);
        body[4] = (byte)(reflection ? 1 | 2 : 1);
        body[5] = (byte)polarizerMask;
        body[6] = (byte)orientationMask;
        return body;
    }

    /// <summary>A refusal's payload when it is exactly one printable string (u8 length + text); null otherwise.</summary>
    internal static string? ReasonText(byte[] payload)
    {
        if (payload.Length < 2 || payload[0] != payload.Length - 1) return null;
        for (int i = 1; i < payload.Length; i++)
            if (payload[i] is < 0x20 or > 0x7E) return null;
        return Encoding.ASCII.GetString(payload, 1, payload.Length - 1);
    }

    public async Task<FsMuellerStatus?> GetMuellerAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(171, null, ct);
        return status == FsApiStatus.Ok ? ParseMueller(payload) : null;
    }

    /// <summary>The "GetMueller" (cmd 171) reply; null when it is too short. Up to 64 positions (a plate run: polarizer
    /// positions × plate orientations). Appended: 9.13 u8 mmApplied + str, 9.14 f32 angle, 9.15 u8 plateRun and, for a plate
    /// run, u8 K, str plateCal, f32 calTemperature, then per position u8 k, u8 j, i32 units, f32 plateAzimuth, then (9.16)
    /// u8 frame (0 straight-through, 1 reflection).</summary>
    internal static FsMuellerStatus? ParseMueller(byte[] payload)
    {
        try
        {
            var r = new V2Reader(payload);
            var state = (FsMuellerState)r.U8();
            int done = r.U8(), positions = r.U8();
            string message = r.Str();
            if (state != FsMuellerState.Done) return new FsMuellerStatus(state, done, positions, message, null);

            int nLed = r.U8();
            var wvl = new double[nLed];
            for (int m = 0; m < nLed; m++) wvl[m] = r.F32();
            double temperature = r.F32(), seconds = r.F32();
            var head = new double[positions][];
            for (int j = 0; j < positions; j++)
            {
                head[j] = new double[5];
                for (int k = 0; k < 5; k++) head[j][k] = r.F32();
            }
            var list = new List<FsMuellerPosition>(positions);
            for (int j = 0; j < positions; j++)
            {
                var inc = new double[nLed][];
                var det = new double[nLed][];
                for (int m = 0; m < nLed; m++)
                {
                    inc[m] = new double[4];
                    det[m] = new double[4];
                    for (int i = 0; i < 4; i++) inc[m][i] = r.F32();
                    for (int i = 0; i < 4; i++) det[m][i] = r.F32();
                }
                list.Add(new FsMuellerPosition(head[j][0], head[j][1], head[j][2], head[j][3], head[j][4] != 0, inc, det));
            }
            // Firmware 9.13 appends whether the MM calibration is in the incident vectors, and which.
            bool mm = r.HasMore && r.U8() != 0;
            string calibration = r.HasMore ? r.Str() : "No MM calibration: the instrument's firmware is older than 9.13.";
            // Firmware 9.14 appends its calibrated angle of incidence.
            double aoi = r.HasMore ? r.F32() : double.NaN;
            var raw = new FsMuellerRaw(wvl, temperature, seconds, list)
            {
                MmCalibrated = mm, Calibration = calibration, AngleOfIncidence = aoi is > 0 and < 90 ? aoi : double.NaN,
            };
            // Firmware 9.15 appends whether it was a source waveplate run and, if so, the plate at each position.
            if (r.HasMore && r.U8() != 0) raw = ReadPlateRun(r, raw);
            return new FsMuellerStatus(state, done, positions, message, raw);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetMueller response too short.", ex);
            return null;
        }
    }

    /// <summary>A plate run's part of cmd 171 (after its u8 plateRun = 1), and (firmware 9.16) its u8 frame (1 = the reflection
    /// frame, cmd 170 flags bit 1). Too short: the run is kept as a plate run without the per-position plate fields (its incident
    /// states already carry the plate).</summary>
    private static FsMuellerRaw ReadPlateRun(V2Reader r, FsMuellerRaw raw)
    {
        try
        {
            int k = r.U8();
            string plateCal = r.Str();
            double calTemperature = r.F32();
            var positions = new List<FsMuellerPosition>(raw.Positions.Count);
            foreach (var p in raw.Positions)
            {
                int plate = r.U8(), pol = r.U8(), units = r.I32();
                double azimuth = r.F32();
                positions.Add(p with { PlateIndex = plate, PolarizerIndex = pol, PlateUnits = units, PlateAzimuthDeg = azimuth });
            }
            bool reflectionFrame = r.HasMore && r.U8() == 1;
            return raw with
            {
                Positions = positions, PlateRun = true, PlateOrientations = k, PlateCalibration = plateCal,
                PlateCalibrationTemperature = double.IsFinite(calTemperature) && calTemperature != 0 ? calTemperature : double.NaN,
                ReflectionFrame = reflectionFrame,
            };
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetMueller's source waveplate part is too short; the plate fields are left out.", ex);
            return raw with { PlateRun = true };
        }
    }

    public async Task<FsMuellerCalibration?> GetMuellerCalibrationAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(172, null, ct);
        return status == FsApiStatus.Ok ? ParseMuellerCalibration(payload) : null;
    }

    /// <summary>The "GetMMCal" (cmd 172) reply; null when it is too short. Firmware 9.15 appends u8 plateCal and, when 1, the
    /// plate calibration's brightness: u8 K, u8 NP, u8 nLed, f32 c[m][k][j] (LED-major, then orientation, then polarizer).</summary>
    internal static FsMuellerCalibration? ParseMuellerCalibration(byte[] payload)
    {
        var r = new V2Reader(payload);
        FsMuellerCalibration cal;
        try
        {
            bool valid = r.U8() != 0;
            string message = r.Str();
            int nLed = r.U8(), np = r.U8();
            var leds = new List<FsMuellerCalibrationLed>();
            if (valid)
                for (int m = 0; m < nLed; m++)
                {
                    var g = new double[np];
                    for (int j = 0; j < np; j++) g[j] = r.F32();
                    double a = r.F32(), b = r.F32(), spread = r.F32();
                    var k = new double[5];
                    for (int s = 0; s < 5; s++) k[s] = r.F32();
                    var res = new double[5];
                    for (int s = 0; s < 5; s++) res[s] = r.F32();
                    leds.Add(new FsMuellerCalibrationLed(g, a, b, spread, k, res));
                }
            cal = new FsMuellerCalibration(valid, message, leds);
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetMMCal response too short.", ex);
            return null;
        }
        if (!r.HasMore) return cal;
        try
        {
            if (r.U8() == 0) return cal;
            int k = r.U8(), np = r.U8(), nLed = r.U8();
            var c = new double[nLed][][];
            for (int m = 0; m < nLed; m++)
            {
                c[m] = new double[k][];
                for (int o = 0; o < k; o++)
                {
                    c[m][o] = new double[np];
                    for (int j = 0; j < np; j++) c[m][o][j] = r.F32();
                }
            }
            return cal with { Waveplate = new FsWaveplateBrightness(k, np, c) };
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetMMCal's source waveplate part is too short; ignored.", ex);
            return cal;
        }
    }

    // ---- Source waveplate rotator (firmware 9.15, FsApiInfo.HasSourceWaveplate): 173 GetWaveplate, 174 WaveplateControl ----

    public async Task<FsWaveplateState?> GetWaveplateAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(173, null, ct);
        return status == FsApiStatus.Ok ? ParseWaveplate(payload) : null;
    }

    /// <summary>"WaveplateControl" (cmd 174: u8 op [, i32 n]); the answer is the GetWaveplate block. A move (back to the start,
    /// or by n units) answers when it is done.</summary>
    public async Task<FsApiResult<FsWaveplateState>> WaveplateControlAsync(FsWaveplateOp op, int units = 0, CancellationToken ct = default)
    {
        byte[] body = op == FsWaveplateOp.MoveBy ? new byte[5] : new byte[1];
        body[0] = (byte)op;
        if (op == FsWaveplateOp.MoveBy) BitConverter.GetBytes(units).CopyTo(body, 1);
        var (status, payload) = await V2Async(174, body, ct, MotorTimeoutMs);
        return new(status, payload.Length == 0 ? null : ParseWaveplate(payload));
    }

    /// <summary>The GetWaveplate block (cmds 173, 174): u8 present, u8 known, u8 held, u8 calibrated, i32 count, u8 K,
    /// i32 units[K], str message; null when it is too short. Firmware 9.16 appends the plate-mode part
    /// (<see cref="FsWaveplatePlateMode"/>): u8 kPark (255 = none), f32 parkAxisDeg, u8 modelActive, u8 osCalLoaded, str osCalText.</summary>
    internal static FsWaveplateState? ParseWaveplate(byte[] payload)
    {
        var r = new V2Reader(payload);
        FsWaveplateState state;
        try
        {
            bool present = r.U8() != 0, known = r.U8() != 0, held = r.U8() != 0, calibrated = r.U8() != 0;
            int count = r.I32();
            int k = r.U8();
            var units = new int[k];
            for (int i = 0; i < k; i++) units[i] = r.I32();
            state = new FsWaveplateState(present, known, held, calibrated, count, units, r.Str());
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetWaveplate response too short.", ex);
            return null;
        }
        if (!r.HasMore) return state;
        try
        {
            int park = r.U8();
            double axis = r.F32();
            bool active = r.U8() != 0, osCal = r.U8() != 0;
            string text = r.Str();
            bool none = park == 255;
            return state with { PlateMode = new FsWaveplatePlateMode(none ? null : park, none ? double.NaN : axis, active, osCal, text) };
        }
        catch (EndOfStreamException ex)
        {
            AppLog.Error("FS-API v2: GetWaveplate's plate-mode part is too short; ignored.", ex);
            return state;
        }
    }

    // ---- Mapping stage (firmware 9.02+). Each reply comes when the motion is done; homing an R-theta stage first
    // can take tens of seconds, and a timeout drops the connection, so these allow generously. ----

    private const int StageTimeoutMs = 120000;

    public async Task<FsStageState?> GetStageAsync(CancellationToken ct = default) => (await GetStageResultAsync(ct)).Value;

    public async Task<FsApiResult<FsStageState>> GetStageResultAsync(CancellationToken ct = default)
    {
        var (status, payload) = await V2Async(137, null, ct);
        return new(status, status == FsApiStatus.Ok ? TryReadStage(new V2Reader(payload)) : null);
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

    /// <summary>"ReleaseControl" (cmd 104), best-effort, 1 s for the answer, while this connection holds control: answered, the
    /// key is renewed. Not sent or not answered (a command in flight, a failed connection), and without control (after a
    /// drop), the key is kept with a resume window: the instrument may still hold the claim, orphaned once the connection
    /// closes, and this program's next connect within the lease resumes it.</summary>
    /// <param name="closing">The connection closes next: wait at most 1 s for a command in flight (then skip the release;
    /// the instrument waits out the lease), and a failure isn't a drop. Otherwise the release waits its turn like any
    /// command (skipping it would leave the claim held, renewed by every later command) and ControlState is read again.</param>
    private async Task ReleaseAsync(bool closing)
    {
        byte[] key = Key;
        bool held = _holdsControl;
        _holdsControl = false;   // first: a failure below opens no resume window itself (this method decides)
        RemoveHolder();
        // Without control there is nothing to release. The key stays: after a drop it resumes the orphaned claim, and it may
        // be another connection's in this process (an SDK program that reconnected, then disposed the lost Instrument).
        if (!held) return;
        // Nor over a failed connection whose drop is being reported (an SDK program disposing the lost Instrument from its
        // Disconnected handler): its resume window is open already.
        if (_state != FsConnectionState.Connected)
        {
            ControlStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        var (status, payload) = await V2Async(104, key, CancellationToken.None, ReleaseTimeoutMs, dropOnFailure: !closing,
            lockWaitMs: closing ? ReleaseTimeoutMs : Timeout.Infinite);
        // Answered: nothing is held under this key any more. Otherwise the claim may still stand, orphaned when the
        // connection closes (only after the command in flight returns).
        if (status is not (FsApiStatus.CommFailure or FsApiStatus.NotAvailable)) EndClaimIdentity();
        else OpenResumeWindow(_ioBusyUntilUtc);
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
        var none = CancellationToken.None;   // a cancel is taken between commands, never during one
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

            // The CRC runs along with the pieces (as the firmware's does), not over the whole file at the end.
            uint crc = 0xFFFFFFFFu;
            for (int off = 0; off < data.Length; off += piece)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(piece, data.Length - off);
                var chunk = new byte[4 + n];
                BitConverter.GetBytes((uint)off).CopyTo(chunk, 0);
                Buffer.BlockCopy(data, off, chunk, 4, n);
                crc = Crc32Update(crc, data, off, n);
                (status, _) = await V2Async(161, chunk, none);
                if (status != FsApiStatus.Ok) return status;
                sent += n;
                progress?.Report((double)sent / total);
            }
            (status, _) = await V2Async(162, BitConverter.GetBytes(~crc), none);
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

    /// <summary>CRC-32 (IEEE, as zip uses), the firmware's check on each uploaded file: <paramref name="crc"/> carried on over
    /// <paramref name="count"/> bytes from <paramref name="offset"/> (start at 0xFFFFFFFF; the file's CRC is the complement).</summary>
    private static uint Crc32Update(uint crc, byte[] data, int offset, int count)
    {
        for (int i = offset; i < offset + count; i++)
        {
            crc ^= data[i];
            for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
        }
        return crc;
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
            // The firmware's strings are UTF-8 (model names); a character cut at its 255-byte limit decodes as U+FFFD.
            return Encoding.UTF8.GetString(b);
        }
    }
}
