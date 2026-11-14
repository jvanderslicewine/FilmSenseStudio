using System;

namespace FilmSenseStudio.Services;

/// <summary>One System Calibration run as finished in this session.</summary>
/// <param name="Outcome">"Succeeded", "Failed", "Cancelled" or "Ended".</param>
/// <param name="Message">The instrument's result text (system + off-sample), plain text.</param>
public sealed record SystemCalibrationRun(DateTime Time, string Outcome, string Message);

/// <summary>
/// The last System Calibration run of this session. The calibration dialog only tells the user
/// Succeeded / Failed; the details (instrument messages, calibration values) are shown on the
/// production screen (Factory Setup ▸ Instrument), which reads this plus the instrument's own
/// calibration results.
/// </summary>
public static class SystemCalibrationRecord
{
    public static SystemCalibrationRun? Last { get; private set; }

    /// <summary>Increments on every finished run, so viewers can tell when to reload.</summary>
    public static int RunCount { get; private set; }

    public static void Record(SystemCalibrationRun run)
    {
        Last = run;
        RunCount++;
    }
}
