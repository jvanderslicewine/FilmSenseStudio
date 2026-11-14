#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Calibration;

/// <summary>Progress of a System Calibration (a monotonic bar with roughly time-proportional units).</summary>
public sealed record SystemCalProgress(double Value, double Maximum, string Text);

/// <summary>How a System Calibration ended. <see cref="StartFailure"/> is set when it never started (the
/// instrument's alignment/signal check refused it). Fit Diffs are raw; texts are plain (HTML removed).</summary>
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

    /// <summary>Every reported number, by name, for the production history (Fit Diffs raw).</summary>
    public Dictionary<string, double> StageValues()
    {
        var v = new Dictionary<string, double>();
        if (SystemFitDiff is { } fd) v[CalStageKind.FitDiff] = fd;
        if (OffSampleFitDiff is { } ofd) v[CalStageKind.OffSampleFitDiff] = ofd;
        if (Values is { } c)
        {
            v["Src Rot"] = c.SrcRot; v["Det Rot"] = c.DetRot; v["Angle"] = c.Angle; v["Ave Int"] = c.AveInt;
            v["AlignX Cal"] = c.AlignX; v["AlignY Cal"] = c.AlignY; v["FrontX Cal"] = c.FrontX; v["FrontY Cal"] = c.FrontY;
            v["Ave S0"] = c.AveS0; v["Ave S1"] = c.AveS1; v["Ave W"] = c.AveW; v["Ave DP"] = c.AveDP;
            v["Pol Offset"] = c.PolOffset; v["Pol Offset Err"] = c.PolOffsetErr;
        }
        return v;
    }

    /// <summary>The instrument's report as one text.</summary>
    public string Report => string.Join("\n", SystemResult, OffSampleResult).Trim();
}

/// <summary>
/// Runs the instrument's System Calibration (FS-API v2 150/151, firmware 9.x+) on the loaded and aligned
/// calibration wafer: start (the instrument checks signal and alignment first), poll every second with
/// progress, and read the calibration values (cmd 64) at the end. Cancelling aborts it on the instrument
/// and waits for it to report cancelled. Shared by the System Calibration dialog and the Wavelength
/// Calibration procedure.
/// </summary>
public static class SystemCalRunner
{
    /// <summary>True when the connected instrument can run System Calibration from FS Studio.</summary>
    public static bool IsAvailable(IFsApiService fs) =>
        fs.Api2Info is { } i && i.HasPolarizerMotor && i.Supports(140) && i.Supports(141) && i.Supports(142)
        && i.Supports(150) && i.Supports(151);

    public static async Task<SystemCalOutcome> RunAsync(IFsApiService fs, IProgress<SystemCalProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new SystemCalProgress(0, 10, "Checking the alignment and signal…"));
        var r = await fs.StartSystemCalibrationAsync();
        if (r.Value is not { Started: true } started)
        {
            string why = r.Value is { } v
                ? $"{Clean(v.Message)} (AlignX {v.AlignX:+0.000;-0.000}, AlignY {v.AlignY:+0.000;-0.000}, intensity {v.Intensity:0.0})"
                : r.Status switch
                {
                    FsApiStatus.Busy => "The instrument is busy (measuring or calibrating).",
                    FsApiStatus.NotSupported => "This instrument has no polarizer motor; System Calibration needs it.",
                    _ => $"The instrument didn't start the calibration ({r.Status}).",
                };
            AppLog.Warn($"System Calibration not started: {why}");
            return new SystemCalOutcome(FsSystemCalState.None, why, null, null, "", "", null);
        }
        AppLog.Info($"System Calibration started (check: AlignX {started.AlignX:F4}, AlignY {started.AlignY:F4}, intensity {started.Intensity:F2}).");

        var tracker = new ProgressTracker();
        bool aborted = false;
        FsSystemCalStatus? s = null;
        DateTime? abortedAt = null;
        while (true)
        {
            await Task.Delay(1000);
            if (ct.IsCancellationRequested && !aborted)
            {
                aborted = true;
                abortedAt = DateTime.UtcNow;
                progress?.Report(new SystemCalProgress(tracker.Value, tracker.Maximum, "Cancelling…"));
                await fs.AbortAsync();
            }
            try { s = await fs.GetSystemCalibrationAsync(); }
            catch (Exception ex) { AppLog.Error("System Calibration status poll failed", ex); }
            if (s == null)
            {
                // Lost contact: give up after a minute of an abort with no answer.
                if (abortedAt is { } at && DateTime.UtcNow - at > TimeSpan.FromSeconds(60)) break;
                continue;
            }
            if (s.State != FsSystemCalState.Running) break;
            if (!aborted) progress?.Report(tracker.Update(s));
        }

        if (s == null) return new SystemCalOutcome(FsSystemCalState.Cancelled, null, null, null, "", "", null);

        FsCalibrationResults? values = null;
        if (s.State == FsSystemCalState.Succeeded)
        {
            try { values = await fs.GetCalibrationResultsAsync(); }
            catch (Exception ex) { AppLog.Error("System Calibration: reading the calibration values failed", ex); }
        }
        var outcome = new SystemCalOutcome(s.State, null,
            s.SystemFitDiff ?? ParseFitDiff(s.SystemResult), s.OffSampleFitDiff ?? ParseFitDiff(s.OffSampleResult),
            Clean(s.SystemResult), Clean(s.OffSampleResult), values);
        AppLog.Info($"System Calibration finished: {s.State}. {outcome.Report.Replace('\n', ' ')}");
        return outcome;
    }

    /// <summary>"Sys. Cal. Fit Diff.=0.0012" in an instrument result text → 0.0012 (raw), for firmware that
    /// does not return the full-precision value.</summary>
    public static double? ParseFitDiff(string text)
    {
        var m = Regex.Match(text ?? "", @"Fit Diff\.?\s*=\s*([-+0-9.eE]+)");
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

    // Progress units, roughly proportional to time: the polarizer home calibration, one per polarizer
    // position, then the fit (about 30 s: a preliminary fit plus ~7 iterations of the full fit), then the
    // polarizer-offset step and saving. The fit's iterations come from the instrument's step text,
    // "Fitting Calibration Data (pre-fit iteration N)" / "(fit iteration N)".
    private sealed class ProgressTracker
    {
        private const double HomeCalUnits = 2, PreFitUnits = 2, FitIterations = 7, FinishUnits = 2;
        private static readonly Regex FitIterationText = new(@"(pre-)?fit iteration (\d+)", RegexOptions.IgnoreCase);

        public double Value { get; private set; }
        public double Maximum { get; private set; } = 10;

        public SystemCalProgress Update(FsSystemCalStatus s)
        {
            double fitStart = HomeCalUnits + s.Positions;
            double fitEnd = fitStart + PreFitUnits + FitIterations;
            Maximum = fitEnd + FinishUnits;
            double value;
            string text;
            if (s.Step < 0)
            {
                value = HomeCalUnits / 2;
                text = "Calibrating the polarizer home position…";
            }
            else if (s.Step < s.Positions)
            {
                value = HomeCalUnits + s.Step + 0.5;
                text = $"Measuring polarizer position {s.Step + 1} of {s.Positions}…";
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
