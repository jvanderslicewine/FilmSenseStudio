#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Calibration;

/// <summary>How a source waveplate calibration ended. <see cref="StartFailure"/> is set when it never started. <see cref="Result"/>
/// is the plate calibration as the instrument reports it (cmd 157's tail); <see cref="Waveplate"/> the rotator's state after it
/// (cmd 173).</summary>
public sealed record WaveplateCalOutcome(
    FsSystemCalState State,
    string? StartFailure,
    FsStraightThroughCalStatus? Status,
    FsWaveplateCalibration? Result,
    FsWaveplateState? Waveplate)
{
    public bool Started => StartFailure == null;

    /// <summary>The instrument stopped answering while it ran (for about 2 minutes) and no Abort stopped it: the instrument carries
    /// on by itself, since the calibration needs no operator steps, and saves its result
    /// (<see cref="WaveplateCalibrationRunner.ConnectionLostText"/>).</summary>
    public bool ConnectionLost { get; init; }

    /// <summary>The calibration ran to its fit (passed or not: a plate calibration is saved either way).</summary>
    public bool Finished => State is FsSystemCalState.Succeeded or FsSystemCalState.Failed && Result is { IsWaveplate: true, HasResult: true };

    /// <summary>Its Fit Diff is within the straight-through tolerance.</summary>
    public bool Passed => Finished && Result!.Passed;

    /// <summary>The instrument's report (plain text).</summary>
    public string Report => Status is { } s ? SystemCalRunner.Clean(s.Result) : "";
}

/// <summary>
/// Runs the source waveplate's straight-through calibration (FS-API v2 cmd 155 mode 1, firmware 9.15, on an instrument with
/// the rotator, <see cref="FsApiInfo.HasSourceWaveplate"/>): the plate mounted, nothing else in the beam, no operator steps.
/// The instrument measures 8 plate orientations × its 8 polarizer calibration positions and fits the plate; its own
/// calibration isn't changed. From firmware 9.16 the plate ends at the park (the orientation nearest +45°) of the calibration in
/// use if that one passed (a failed fit doesn't replace a usable one), else back where it started. Polls cmd 157 every second
/// with progress from its step / steps, reads the result from the reply's tail and the rotator's state (cmd 173) at the end.
/// Cancelling aborts it on the instrument and waits for it to say so. Used by Factory Setup ▸ Instrument (FS-API) ▸ Status ▸
/// Source waveplate (<c>WaveplateCalibrationSession</c>); the Wavelength Calibration procedure refuses an instrument with the
/// rotator.
/// </summary>
public static class WaveplateCalibrationRunner
{
    private static readonly CultureInfo Ci = CultureInfo.CurrentCulture;

    /// <summary>Where the plate is calibrated in the app (the status notes point there).</summary>
    public const string CalibratePath = "Factory Setup ▸ Instrument (FS-API) ▸ Status ▸ Source waveplate ▸ Calibrate";

    /// <summary>What a connection lost during the calibration means, and what to do.</summary>
    public const string ConnectionLostText =
        "The connection was lost during the source waveplate calibration. The instrument carries on by itself (the calibration " +
        "needs no operator steps) and saves its result, so don't start it again. Reconnecting while it still runs may stop it: " +
        "wait until it has finished (a few minutes), then reconnect; Factory Setup ▸ Instrument (FS-API) ▸ Status ▸ Source " +
        "waveplate then shows the result.";

    /// <summary>Raised (on the caller's context) when the rotator's state (cmd 173) may have changed: a source waveplate
    /// calibration this app started has ended, however it ended, or a move was made from the Instrument tool. Hardware Status
    /// reads the state again.</summary>
    public static event Action? StateChanged;

    /// <summary>Raises <see cref="StateChanged"/>.</summary>
    public static void NotifyStateChanged() => StateChanged?.Invoke();

    /// <summary>True when the connected instrument has the rotator and its calibration commands.</summary>
    public static bool IsAvailable(IFsApiService fs) =>
        fs.Api2Info is { HasSourceWaveplate: true } i && i.HasPolarizerMotor && i.Supports(155) && i.Supports(157);

    public static async Task<WaveplateCalOutcome> RunAsync(IFsApiService fs, double secondsPerPosition,
        IProgress<SystemCalProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new SystemCalProgress(0, 1, "Starting the source waveplate calibration…"));
        var start = await fs.StartWaveplateCalibrationAsync(secondsPerPosition);
        if (start.Status != FsApiStatus.Ok)
        {
            string? reason = start.Value is { Length: > 0 } t ? t.Trim() : null;
            string why = start.Status switch
            {
                FsApiStatus.Busy => "The instrument is busy (measuring or calibrating).",
                // The firmware says why (no rotator, or not 8 polarizer positions); without a reason, it has no polarizer motor.
                FsApiStatus.NotSupported => reason != null ? $"The instrument refused it: {reason}"
                    : "The instrument refused it: the calibration needs its polarizer motor.",
                FsApiStatus.BadArgument => "The instrument refused the time per position (it takes at most 60 s).",
                FsApiStatus.NotAvailable => "This instrument's firmware has no source waveplate calibration (it needs 9.15 or later and the rotator).",
                FsApiStatus.CommFailure => "No answer from the instrument (the connection was lost).",
                _ => $"The instrument didn't start it ({start.Status})." + (reason != null ? $" {reason}" : ""),
            };
            AppLog.Warn($"Source waveplate calibration not started: {why}");
            return new WaveplateCalOutcome(FsSystemCalState.None, why, null, null, null);
        }
        AppLog.Info($"Source waveplate calibration started ({(secondsPerPosition > 0 ? $"{secondsPerPosition:0.###} s" : "the standard time")} per position).");
        try { return await FollowAsync(fs, progress, ct); }
        finally { NotifyStateChanged(); }
    }

    /// <summary>Polls a started calibration (cmd 157) until it ends. Without an answer from the instrument it gives up: after a
    /// minute when an Abort stopped it (cancelled), else after <see cref="SystemCalRunner.ContactLostAfter"/> (connection lost: it
    /// carries on by itself).</summary>
    private static async Task<WaveplateCalOutcome> FollowAsync(IFsApiService fs, IProgress<SystemCalProgress>? progress, CancellationToken ct)
    {
        bool aborted = false, abortReached = false;
        string? wrongKind = null;
        FsStraightThroughCalStatus? s = null;
        DateTime? lostSince = null;
        double last = 0, lastMax = 1;
        while (true)
        {
            await Task.Delay(1000);
            if ((ct.IsCancellationRequested || wrongKind != null) && !aborted)
            {
                aborted = true;
                progress?.Report(new SystemCalProgress(last, lastMax, "Cancelling…"));
            }
            // Abort on the instrument (true: it was running, so it stops); one that didn't reach it is sent again once the
            // instrument answers.
            if (aborted && !abortReached && lostSince == null) abortReached = await fs.AbortAsync() is true;
            FsStraightThroughCalStatus? reply = null;
            try { reply = await fs.GetStraightThroughCalibrationAsync(); }
            catch (Exception ex) { AppLog.Error("Source waveplate calibration status poll failed", ex); }
            if (reply == null)
            {
                // Lost contact. FS Studio's automatic reconnect may resume it, so keep trying: a minute after an Abort that
                // stopped it, else up to the lost-contact limit.
                lostSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - lostSince > (abortReached ? TimeSpan.FromSeconds(60) : SystemCalRunner.ContactLostAfter)) break;
                continue;
            }
            lostSince = null;
            s = reply;
            if (s.State != FsSystemCalState.Running) break;
            // Waiting for the operator without the plate's mode in the reply: the instrument runs its standard calibration (the
            // waveplate knob's), which this must never leave waiting at the knob.
            if (s.Waiting && s.Waveplate is not { IsWaveplate: true } && wrongKind == null)
            {
                wrongKind = "The instrument started its standard straight-through calibration (it is waiting for the waveplate knob) " +
                            "instead of the source waveplate's, so it was cancelled.";
                AppLog.Warn("Source waveplate calibration: " + wrongKind);
                continue;
            }
            if (!aborted)
            {
                var p = Progress(s);
                last = p.Value;
                lastMax = p.Maximum;
                progress?.Report(p);
            }
        }

        FsWaveplateState? waveplate = null;
        try { if (fs.ConnectionState == FsConnectionState.Connected && fs.Api2Info?.Supports(173) == true) waveplate = await fs.GetWaveplateAsync(); }
        catch (Exception ex) { AppLog.Error("Source waveplate calibration: reading the rotator's state failed", ex); }

        if (wrongKind != null) return new WaveplateCalOutcome(FsSystemCalState.Cancelled, wrongKind, s, null, waveplate);
        if (lostSince != null || s == null)
        {
            // An Abort that stopped it ends it; otherwise it runs on by itself (no operator steps) and saves its result.
            if (abortReached) return new WaveplateCalOutcome(FsSystemCalState.Cancelled, null, null, null, waveplate);
            AppLog.Warn($"Source waveplate calibration: no answer from the instrument for {SystemCalRunner.ContactLostAfter.TotalMinutes:0} " +
                        "minutes; it carries on by itself.");
            return new WaveplateCalOutcome(FsSystemCalState.Running, null, null, null, waveplate) { ConnectionLost = true };
        }
        var outcome = new WaveplateCalOutcome(s.State, null, s, s.Waveplate is { IsWaveplate: true } w ? w : null, waveplate);
        AppLog.Info($"Source waveplate calibration finished: {s.State}" +
                    (outcome.Result is { HasResult: true } r ? $", Fit Diff {r.FitDiff:0.000000}, {(r.Passed ? "passed" : "did NOT pass")}." : ".") +
                    (outcome.Report.Length > 0 ? " " + outcome.Report.Replace('\n', ' ') : ""));
        return outcome;
    }

    /// <summary>Progress units: one per acquisition (plate orientation × polarizer position), then the fit (an eighth of them).</summary>
    private static SystemCalProgress Progress(FsStraightThroughCalStatus s)
    {
        var w = s.Waveplate;
        if (w is not { IsWaveplate: true, Steps: > 0 }) return new SystemCalProgress(0, 1, "Calibrating the source waveplate…");
        int steps = w.Steps, per = w.OrientationCount > 0 ? Math.Max(1, steps / w.OrientationCount) : 8;
        double fit = Math.Max(4, steps / 8.0), max = steps + fit;
        if (s.Step < 0) return new SystemCalProgress(0.25, max, "Homing the polarizer…");
        if (w.Step < steps)
            return new SystemCalProgress(w.Step + 0.5, max,
                $"Measuring: plate orientation {w.Step / per + 1} of {Math.Max(1, steps / per)}, polarizer position {w.Step % per + 1} of {per}…");
        return new SystemCalProgress(steps + fit / 2, max, "Fitting the source waveplate calibration…");
    }

    /// <summary>The plate calibration in a few words: its Fit Diff (×1000, as the app shows RMSEs) and whether it passed.
    /// <paramref name="tolerance"/> (cmd 157's straight-through tolerance, raw) tells a Fit Diff over it from another failed check
    /// (the instrument also checks the plate's brightness).</summary>
    public static string Summary(FsWaveplateCalibration r, float? tolerance = null) =>
        r.HasResult
            ? $"Fit Diff {(r.FitDiff * 1000).ToString("0.000", Ci)} (×1000) · " +
              (r.Passed ? "within the straight-through tolerance"
               : tolerance is not { } tol ? "did not pass"
               : r.FitDiff >= Math.Abs(tol) ? "OVER the straight-through tolerance"
               : "did not pass the instrument's checks")
            : "No source waveplate calibration has finished yet.";

    /// <summary>The plate calibration as a table (fixed-width text): per LED its retardance, axis offset, diattenuation and held
    /// rotary power; per orientation its motor count and azimuth; the default orientation pair. <paramref name="wavelengths"/>
    /// (the LEDs' peaks, in the instrument's order) label the LEDs when known; <paramref name="tolerance"/>: see <see cref="Summary"/>.</summary>
    public static string Describe(FsWaveplateCalibration r, IReadOnlyList<double>? wavelengths = null, float? tolerance = null)
    {
        var sb = new StringBuilder();
        sb.Append(Summary(r, tolerance)).Append('\n');
        if (!r.HasResult) return sb.ToString().TrimEnd();
        sb.Append("LED        Retardance      Axis   Diattenuation   Rotary power (held)\n");
        for (int m = 0; m < r.Leds.Count; m++)
        {
            var l = r.Leds[m];
            string led = wavelengths is { } w && m < w.Count && w[m] > 0 ? $"{w[m].ToString("0", Ci)} nm" : $"LED {m + 1}";
            sb.Append(led.PadRight(8))
              .Append($"{l.RetardanceDeg.ToString("+0.000;-0.000", Ci)}°".PadLeft(13))
              .Append($"{l.AxisDeg.ToString("+0.000;-0.000", Ci)}°".PadLeft(10))
              .Append(l.Diattenuation.ToString("+0.00000;-0.00000", Ci).PadLeft(16))
              .Append($"{l.RotaryPowerDeg.ToString("0.000", Ci)}°".PadLeft(14)).Append('\n');
        }
        sb.Append("Orientation   Units     Azimuth\n");
        for (int k = 0; k < r.Orientations.Count; k++)
        {
            var o = r.Orientations[k];
            sb.Append($"{k + 1}".PadLeft(6)).Append(o.Units.ToString(Ci).PadLeft(13))
              .Append($"{o.AzimuthDeg.ToString("+0.000;-0.000", Ci)}°".PadLeft(12)).Append('\n');
        }
        sb.Append($"Measurements use orientations {r.BestA + 1} and {r.BestB + 1} (condition number {r.BestCondition.ToString("0.00", Ci)})");
        return sb.ToString();
    }

    /// <summary>The rotator's state in a few words (Hardware Status, the Instrument tool): present, calibrated, not calibrated,
    /// its last calibration not passed, or its position unknown.</summary>
    public static string StateText(FsWaveplateState w) =>
        !w.Present ? "Not detected"
        : !w.PositionKnown ? "Present, position unknown (run the straight-through calibration again)"
        : !w.Calibrated && LastCalibrationFailed(w) ? "Present, last calibration did not pass (calibrate again)"
        : !w.Calibrated ? "Present, not calibrated (run the straight-through calibration)"
        : "Present, calibrated";

    /// <summary>Hardware Status's "Source waveplate" row: <see cref="StateText"/>, and from firmware with the plate-mode model
    /// (9.16, cmd 173's tail) where the plate parks for ordinary measurements (its orientation, counted from 1 as the app shows
    /// them, its motor count and its fast axis) and whether a System Calibration made with it is loaded.</summary>
    public static string StatusText(FsWaveplateState w)
    {
        string state = StateText(w);
        if (w is not { Present: true, PlateMode: { } pm }) return state;
        string park;
        if (pm.ParkIndex is int k)
        {
            var where = new List<string>();
            if (k < w.CalibrationUnits.Count) where.Add($"{w.CalibrationUnits[k].ToString(Ci)} units");
            if (double.IsFinite(pm.ParkAxisDeg)) where.Add($"axis {pm.ParkAxisDeg.ToString("+0.00;-0.00", Ci)}°");
            park = $"Park: orientation {k + 1}" + (where.Count > 0 ? $" ({string.Join(", ", where)})" : "")
                   + (pm.ModelActive ? "" : "; measurements don't include the plate until it is calibrated again");
        }
        else park = "Park: none (no plate calibration)";
        // Without it the instrument measures with the normal System Calibration's off-sample values (firmware 9.16).
        string text = pm.SystemCalibrationText.Trim();
        string system = "System Calibration with the source waveplate: " + (pm.SystemCalibrationLoaded ? "loaded" : "none")
                        + (text.Length > 0 ? $" ({text})" : "")
                        + (!pm.SystemCalibrationLoaded && pm.ModelActive ? "; run System Calibration" : "");
        return $"{state}\n{park}\n{system}";
    }

    /// <summary>Why a reflection Mueller matrix measurement can't use the plate (firmware 9.16: there is no System Calibration
    /// made with the source waveplate, which turns its states into the sample's frame), and where to run it (for a status note).</summary>
    public static string NoPlateSystemCalText(FsWaveplateState? w, string? reason = null)
    {
        string why = (reason ?? (w?.PlateMode?.SystemCalibrationText is { Length: > 0 } t ? t : "")).Trim();
        return "A reflection Mueller matrix measurement with the source waveplate needs a System Calibration made with it, and " +
               "there is none" + (why.Length > 0 ? $" (instrument: {why})" : "") + ". Run System Calibration: " +
               SystemCalRunner.CalibratePath + " (with the rotator installed it is the System Calibration with the source waveplate).";
    }

    /// <summary>The instrument has a plate calibration loaded (it lists its orientations) that it doesn't count as calibrated,
    /// its position being known: that calibration did not pass (its Fit Diff over the straight-through tolerance, or its
    /// brightness implausible). The instrument keeps a calibration that didn't pass, since its results are the diagnosis.</summary>
    private static bool LastCalibrationFailed(FsWaveplateState w) => w.Present && w.PositionKnown && !w.Calibrated && w.CalibrationUnits.Count > 0;

    /// <summary>Why a Mueller run (or <paramref name="what"/>: e.g. the System Calibration with the source waveplate) can't use the
    /// plate, and what to do (for a status note).</summary>
    public static string NotReadyText(FsWaveplateState w, string what = "a Mueller matrix measurement")
    {
        string how = $"Run its straight-through calibration, with the rotator installed and no sample (air): {CalibratePath}.";
        string text = !w.Present
            ? "The instrument reports no source waveplate rotator now (it is detected when the instrument software starts: plug it in, then restart the instrument)."
            : !w.PositionKnown
                ? "The source waveplate's position is unknown (a move was interrupted), so its calibration no longer applies. " + how
                : LastCalibrationFailed(w)
                    ? $"The source waveplate's last calibration did not pass, so {what} can't run. " + how
                    : $"The source waveplate isn't calibrated, so {what} can't run yet. " + how;
        return string.IsNullOrWhiteSpace(w.Message) ? text : $"{text} (Instrument: {w.Message.Trim()})";
    }
}
