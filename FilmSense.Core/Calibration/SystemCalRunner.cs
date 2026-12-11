#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Calibration;

/// <summary>Progress of a System Calibration (a monotonic bar with roughly time-proportional units).</summary>
public sealed record SystemCalProgress(double Value, double Maximum, string Text);

/// <summary>How a System Calibration ended. <see cref="StartFailure"/> is set when it never started (the
/// instrument's alignment/signal check refused it, or it was cancelled first). RMSEs are raw; texts are plain (HTML removed).</summary>
public sealed record SystemCalOutcome(
    FsSystemCalState State,
    string? StartFailure,
    double? SystemFitDiff,
    double? OffSampleFitDiff,
    string SystemResult,
    string OffSampleResult,
    FsCalibrationResults? Values)
{
    public bool Started => StartFailure == null;
    public bool Succeeded => State == FsSystemCalState.Succeeded;

    /// <summary>The instrument's report as one text.</summary>
    public string Report => string.Join("\n", SystemResult, OffSampleResult).Trim();

    /// <summary>It was a System Calibration with the source waveplate (firmware 9.16, cmd 151's plateMode): saved separately
    /// from the normal System Calibration, which it leaves as it was.</summary>
    public bool PlateMode { get; init; }

    /// <summary>The instrument stopped answering while it ran (for about 2 minutes) and no Abort stopped it: it carries on by
    /// itself, so the outcome is unknown and it may have finished and saved the calibration
    /// (<see cref="SystemCalRunner.ContactLostText"/>). <see cref="State"/> is then Running.</summary>
    public bool ContactLost { get; init; }
}

/// <summary>
/// Runs the instrument's System Calibration (FS-API v2 150/151, firmware 9.x+) on the loaded and aligned
/// calibration wafer: start (the instrument checks signal and alignment first), poll every second with
/// progress, and read the calibration values (cmd 64) at the end. Cancelling aborts it on the instrument
/// and waits for it to report cancelled; when the instrument stops answering for about 2 minutes the outcome is
/// <see cref="SystemCalOutcome.ContactLost"/>. Shared by the System Calibration dialog and the Wavelength
/// Calibration procedure. With the source waveplate rotator it is the source waveplate's System Calibration
/// (<see cref="CalibratesWithWaveplate"/>, firmware 9.16), and on firmware that can't calibrate with the rotator
/// installed (9.15) it isn't started (<see cref="WaveplateMustBeRemoved"/>).
/// </summary>
public static class SystemCalRunner
{
    /// <summary>True when the connected instrument can run System Calibration from FS Studio.</summary>
    public static bool IsAvailable(IFsApiService fs) =>
        fs.Api2Info is { } i && i.HasPolarizerMotor && i.Supports(140) && i.Supports(141) && i.Supports(142)
        && i.Supports(150) && i.Supports(151);

    /// <summary>The instrument has the source waveplate rotator and its firmware calibrates with it (the plate-mode model,
    /// capability bit 6, firmware 9.16): its System Calibration is then made with the source waveplate, as a plate run on the
    /// calibration wafer, and saved separately from the normal one (made without the rotator, which it leaves as it was).</summary>
    public static bool CalibratesWithWaveplate(FsApiInfo? info) => info is { HasSourceWaveplate: true, HasPlateModeModel: true };

    /// <summary>The rotator is installed but the firmware has no plate-mode model (9.15): a System Calibration would be made
    /// with the plate in the beam and its model leaving the plate out, and would replace the instrument's calibration with a
    /// wrong one. The rotator must come out first, and the instrument be restarted (it detects the rotator only when its
    /// software starts).</summary>
    public static bool WaveplateMustBeRemoved(FsApiInfo? info) => info is { HasSourceWaveplate: true, HasPlateModeModel: false };

    /// <summary>What a System Calibration with the source waveplate is called.</summary>
    public const string WaveplateName = "System Calibration with the source waveplate";

    /// <summary>Its description (the dialog and the Wavelength Calibration procedure).</summary>
    public const string WaveplateText =
        "The source waveplate rotator is installed, so this is a System Calibration with the source waveplate (it turns through " +
        "its 8 calibrated orientations): the instrument measures the calibration wafer at every orientation and polarizer " +
        "position (64 acquisitions, about 2 minutes). It is saved separately from the normal System Calibration, which stays " +
        "as it is for measurements without the rotator.";

    /// <summary>Why a System Calibration can't run on a firmware without the plate-mode model while the rotator is installed.</summary>
    public const string WaveplateRemoveText =
        "The source waveplate rotator is installed, and this instrument's firmware can't make a System Calibration with it (its " +
        "model would leave the plate out, so the calibration would be wrong). Remove the rotator and restart the instrument (it " +
        "detects the rotator only when its software starts), or update the instrument software: 9.16 and later calibrate with " +
        "the source waveplate.";

    /// <summary>Where System Calibration is run in the app (the status notes point there).</summary>
    public const string CalibratePath = "the System Calibration… button at the bottom of the Measurement panel, with the clean calibration wafer";

    /// <summary>What a <see cref="SystemCalOutcome.ContactLost"/> outcome means, and what to do.</summary>
    public const string ContactLostText =
        "The connection was lost during the calibration, so its outcome is unknown: the instrument may have finished and " +
        "saved it. Reconnect, and run the System Calibration again before measuring.";

    /// <summary>No answer from the instrument this long while a calibration runs: its outcome is unknown. Covers FS Studio's
    /// automatic reconnect, which resumes this program's control claim within its lease (30 s) and margin, extended once at most.
    /// Also the limit for the source waveplate calibration and the procedure's straight-through calibration.</summary>
    internal static readonly TimeSpan ContactLostAfter = TimeSpan.FromMinutes(2);

    /// <param name="thermalOxideReference">The sample is a thermal oxide on silicon (25 nm nominal; the instrument fits its
    /// thickness and accepts 5 to 50 nm), not the calibration wafer's native oxide (firmware 9.26:
    /// <see cref="FsApiInfo.SystemCalTakesReference"/>).</param>
    public static async Task<SystemCalOutcome> RunAsync(IFsApiService fs, IProgress<SystemCalProgress>? progress, CancellationToken ct,
        bool thermalOxideReference = false)
    {
        // Cancelled before the start (e.g. during the hand-off from alignment): never start it.
        if (ct.IsCancellationRequested)
            return new SystemCalOutcome(FsSystemCalState.Cancelled, "Cancelled before it started.", null, null, "", "", null);
        if (WaveplateMustBeRemoved(fs.Api2Info))
        {
            AppLog.Warn("System Calibration not started: the source waveplate rotator is installed and the firmware can't calibrate with it.");
            return new SystemCalOutcome(FsSystemCalState.None, WaveplateRemoveText, null, null, "", "", null);
        }
        bool plate = CalibratesWithWaveplate(fs.Api2Info);
        progress?.Report(new SystemCalProgress(0, 10, "Checking the alignment and signal…"));
        var r = await fs.StartSystemCalibrationAsync(thermalOxideReference);
        if (r.Value is not { Started: true } started)
        {
            string why = r.Value is { } v
                // The check measurement's readings, when it was taken (results 1-3: signal or alignment).
                ? Clean(v.Message) + (v.Checked ? $" (AlignX {v.AlignX:+0.000;-0.000}, AlignY {v.AlignY:+0.000;-0.000}, intensity {v.Intensity:0.0})" : "")
                  // 5 (firmware 9.16): the rotator is installed and its plate calibration can't be used: where to calibrate it.
                  + (v.Result == 5 && fs.Api2Info is { HasSourceWaveplate: true }
                      ? $" The source waveplate is calibrated in {WaveplateCalibrationRunner.CalibratePath}." : "")
                : r.Status switch
                {
                    FsApiStatus.Busy => "The instrument is busy (measuring or calibrating).",
                    FsApiStatus.NotSupported => "This instrument has no polarizer motor; System Calibration needs it.",
                    _ => $"The instrument didn't start the calibration ({r.Status}).",
                };
            AppLog.Warn($"System Calibration not started: {why}");
            return new SystemCalOutcome(FsSystemCalState.None, why, null, null, "", "", null);
        }
        AppLog.Info($"{(plate ? WaveplateName : "System Calibration")}{(thermalOxideReference ? " on the thermal oxide reference" : "")} started (check: AlignX {started.AlignX:F4}, " +
                    $"AlignY {started.AlignY:F4}, intensity {started.Intensity:F2}).");
        try { return await FollowAsync(fs, plate, progress, ct); }
        finally
        {
            // Hardware Status: whether a System Calibration made with the source waveplate is loaded now (cmd 173).
            if (plate) WaveplateCalibrationRunner.NotifyStateChanged();
        }
    }

    /// <summary>Polls a started calibration (cmd 151) until it ends, then reads its values. Without an answer from the
    /// instrument it gives up: after a minute when an Abort stopped it (cancelled), else after <see cref="ContactLostAfter"/>
    /// (<see cref="SystemCalOutcome.ContactLost"/>).</summary>
    private static async Task<SystemCalOutcome> FollowAsync(IFsApiService fs, bool plate, IProgress<SystemCalProgress>? progress,
        CancellationToken ct)
    {
        var tracker = new ProgressTracker();
        bool aborted = false, abortReached = false;
        FsSystemCalStatus? s = null;
        DateTime? lostSince = null;
        while (true)
        {
            await Task.Delay(1000);
            if (ct.IsCancellationRequested && !aborted)
            {
                aborted = true;
                progress?.Report(new SystemCalProgress(tracker.Value, tracker.Maximum, "Cancelling…"));
            }
            // Abort on the instrument (true: it was running, so it stops); one that didn't reach it is sent again once the
            // instrument answers.
            if (aborted && !abortReached && lostSince == null) abortReached = await fs.AbortAsync() is true;
            FsSystemCalStatus? reply = null;
            try { reply = await fs.GetSystemCalibrationAsync(); }
            catch (Exception ex) { AppLog.Error("System Calibration status poll failed", ex); }
            if (reply == null)
            {
                // Lost contact. The instrument carries on by itself, so the outcome is unknown unless an Abort stopped it:
                // give up after a minute then (cancelled), else only after the lost-contact limit.
                lostSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - lostSince > (abortReached ? TimeSpan.FromSeconds(60) : ContactLostAfter)) break;
                continue;
            }
            lostSince = null;
            s = reply;
            if (s.State != FsSystemCalState.Running) break;
            if (!aborted) progress?.Report(tracker.Update(s));
        }

        if (lostSince != null || s == null)
        {
            if (abortReached) return new SystemCalOutcome(FsSystemCalState.Cancelled, null, null, null, "", "", null) { PlateMode = plate };
            AppLog.Warn($"{(plate ? WaveplateName : "System Calibration")}: no answer from the instrument for " +
                        $"{ContactLostAfter.TotalMinutes:0} minutes; its outcome is unknown.");
            return new SystemCalOutcome(FsSystemCalState.Running, null, null, null, "", "", null) { PlateMode = plate, ContactLost = true };
        }

        FsCalibrationResults? values = null;
        if (s.State == FsSystemCalState.Succeeded)
        {
            try { values = await fs.GetCalibrationResultsAsync(); }
            catch (Exception ex) { AppLog.Error("System Calibration: reading the calibration values failed", ex); }
        }
        var outcome = new SystemCalOutcome(s.State, null,
            s.SystemFitDiff ?? ParseFitDiff(s.SystemResult), s.OffSampleFitDiff ?? ParseFitDiff(s.OffSampleResult),
            Clean(s.SystemResult), Clean(s.OffSampleResult), values) { PlateMode = s.PlateMode };
        if (plate != s.PlateMode)
            AppLog.Warn($"System Calibration: the instrument reports it {(s.PlateMode ? "with" : "without")} the source waveplate, " +
                        $"its capabilities {(plate ? "with" : "without")} it.");
        AppLog.Info($"{(s.PlateMode ? WaveplateName : "System Calibration")} finished: {s.State}. {outcome.Report.Replace('\n', ' ')}");
        return outcome;
    }

    /// <summary>"Sys. Cal. RMSE.=0.0012" in an instrument result text → 0.0012 (raw), for firmware that
    /// does not return the full-precision value.</summary>
    public static double? ParseFitDiff(string text)
    {
        // the instrument reports "Fit Diff = ..." (also accept "RMSE", should its firmware adopt the new name)
        var m = Regex.Match(text ?? "", @"(?:Fit Diff|RMSE)\.?\s*=\s*([-+0-9.eE]+)");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out double v)
            ? v : null;
    }

    /// <summary>The instrument's result texts are HTML for its web page: plain text here.</summary>
    public static string Clean(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        string s = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, "<[^>]+>", "");
        s = Regex.Replace(s, "&plusmn;?", "±");
        return WebUtility.HtmlDecode(s).Trim();
    }

    // Progress units, roughly proportional to time: the polarizer home calibration, one per acquisition (a polarizer
    // position; with the source waveplate, firmware 9.16, a polarizer position at one plate orientation: 64 of them,
    // counted by cmd 151's step / steps, k·NP + j, with no polarizer home calibration), then the fit (about 30 s: a
    // preliminary fit plus ~7 iterations of the full fit), then the polarizer-offset step (in plate mode too, with the plate
    // parked) and saving.
    // The fit's iterations come from the instrument's step text, "Fitting Calibration Data (pre-fit iteration N)" /
    // "(fit iteration N)".
    private sealed class ProgressTracker
    {
        private const double HomeCalUnits = 2, PreFitUnits = 2, FitIterations = 7, FinishUnits = 2;
        private static readonly Regex FitIterationText = new(@"(pre-)?fit iteration (\d+)", RegexOptions.IgnoreCase);

        public double Value { get; private set; }
        public double Maximum { get; private set; } = 10;

        public SystemCalProgress Update(FsSystemCalStatus s)
        {
            bool counted = s.PlateMode && s.PlateSteps is > 0;
            int all = counted ? s.PlateSteps!.Value : s.Positions;
            int done = counted ? Math.Clamp(s.PlateStep ?? 0, 0, all) : s.Step;
            double fitStart = HomeCalUnits + all;
            double fitEnd = fitStart + PreFitUnits + FitIterations;
            Maximum = fitEnd + FinishUnits;
            double value;
            string text;
            if (s.Step < 0)
            {
                value = HomeCalUnits / 2;
                text = "Calibrating the polarizer home position…";
            }
            else if (done < all)
            {
                value = HomeCalUnits + done + 0.5;
                // With the source waveplate the firmware counts k·NP + j: the plate's orientation k, then the polarizer position j.
                int np = s.Positions > 0 && all % s.Positions == 0 && all > s.Positions ? s.Positions : 0;
                text = !s.PlateMode ? $"Measuring polarizer position {s.Step + 1} of {s.Positions}…"
                    : np > 0 ? $"Measuring {done + 1} of {all}: plate orientation {done / np + 1} of {all / np}, polarizer position {done % np + 1} of {np}…"
                    : $"Measuring {done + 1} of {all} with the source waveplate…";
            }
            else if (FitIterationText.Match(s.StepText) is { Success: true } m)
            {
                int n = int.Parse(m.Groups[2].Value);
                if (m.Groups[1].Success)
                {
                    // The preliminary fit's iteration count varies: approach the end of its share smoothly.
                    value = fitStart + PreFitUnits * (1 - Math.Exp(-n / 4.0));
                    text = $"Fitting the calibration: preliminary fit (iteration {n})…";
                }
                else
                {
                    value = fitStart + PreFitUnits + Math.Min(n - 0.5, FitIterations);
                    text = n <= FitIterations
                        ? $"Fitting the calibration: iteration {n} of about {FitIterations}…"
                        : $"Fitting the calibration: iteration {n}…";
                }
            }
            else if (s.StepText.Contains("PolOffset", StringComparison.OrdinalIgnoreCase))
            {
                value = fitEnd + FinishUnits / 2;
                text = "Calibrating the polarizer offset…";
            }
            else if (s.StepText.Contains("fit done", StringComparison.OrdinalIgnoreCase))
            {
                value = fitEnd;
                text = "Fit done; finishing…";
            }
            else
            {
                value = fitStart;
                text = "Fitting the calibration…";
            }
            Value = Math.Max(Value, value);   // never runs backwards within a run
            return new SystemCalProgress(Value, Maximum, text);
        }
    }
}
