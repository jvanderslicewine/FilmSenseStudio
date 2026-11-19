#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace FilmSenseStudio.Production;

/// <summary>
/// One entry in the PRODUCTION HISTORY: a system's calibration data as it was reported.
///  • A spectrometer (LED lineshape) calibration sent to the instrument, or recorded spectra refit by
///    simulation (how the first references were built): <see cref="Leds"/>.
///  • A Wavelength Calibration procedure run: the same, plus one <see cref="CalStage"/> per step
///    (straight-through, System Calibration, the wavelength-cal fit, the final System Calibration) and the
///    final lineshapes written to the instrument (<see cref="FinalLeds"/>). The record is created when the
///    procedure starts and filled in step by step, so a cancelled run is kept up to where it stopped.
///  • A System Calibration run from the dashboard while Factory Setup mode is on: one stage, no LEDs.
/// </summary>
public sealed class ProductionRecord
{
    /// <summary>Stable identity of the record.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Unit { get; set; } = "";
    /// <summary>"FS-8" or "FS-4" — each instrument type keeps its own production history.</summary>
    public string? Instrument { get; set; }
    /// <summary>Source pinhole ("500 µm" / "200 µm") — both pinholes share their instrument's history.
    /// Null when unknown.</summary>
    public string? Pinhole { get; set; }
    /// <summary>When the calibration was measured (sent: the send time; simulated: the recording's file time;
    /// procedure: when it started).</summary>
    public DateTime Date { get; set; }
    /// <summary>Last change to this record.</summary>
    public DateTime Modified { get; set; }
    public string Source { get; set; } = "";
    public string? SourceFile { get; set; }
    /// <summary>The fit settings used (mixing held/fitted, S, fit start) — provenance.</summary>
    public string? Fit { get; set; }
    public string? AppVersion { get; set; }
    /// <summary>Production-check result when it was sent (sent records only).</summary>
    public string? Check { get; set; }
    /// <summary>Produced with the software simulator (GUI review / training), not a real instrument. Never a
    /// production reference by default, and labeled "(simulated)" in its <see cref="Source"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Simulated { get; set; }
    /// <summary>Counts as a production reference (untick a unit that is not representative).</summary>
    public bool IncludeInReference { get; set; } = true;
    /// <summary>Only in files from before the single-file history (deleted records were kept then);
    /// such records are skipped on load. Never written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Deleted { get; set; }
    /// <summary>Spectrometer calibration, per LED: P Amp W E_L E_R E_L2 E_R2 S Err (the WvlCalData.txt order).
    /// Empty for a record without one (a dashboard System Calibration).</summary>
    public List<double[]> Leds { get; set; } = new();

    /// <summary>The procedure that produced this record ("Wavelength Calibration"); null otherwise.</summary>
    public string? Procedure { get; set; }
    /// <summary>The procedure's outcome: "In progress", "Completed" or "Cancelled".</summary>
    public string? ProcedureStatus { get; set; }
    /// <summary>Every calibration step's reported values, in order (null for records without steps).</summary>
    public List<CalStage>? Stages { get; set; }
    /// <summary>The LED lineshapes written to the instrument after the wavelength-cal fit (same 9 values per
    /// LED as <see cref="Leds"/>; Amp and Err are the spectrometer's). Null when not reached.</summary>
    public List<double[]>? FinalLeds { get; set; }

    [JsonIgnore] public ProductionCheck.CalRun Run => new(Unit, Leds.ToArray());

    /// <summary>The instrument type (falls back to the LED count for records without the tag).</summary>
    [JsonIgnore] public string InstrumentType => Instrument ?? ProductionHistory.InstrumentFor(Leds.Count);

    /// <summary>The record's latest stage of <paramref name="kind"/>, or null.</summary>
    public CalStage? Stage(string kind) => Stages?.LastOrDefault(s => s.Kind == kind);
}

/// <summary>One calibration step's reported values. <see cref="Values"/> holds every number the step
/// reported, by name; RMSEs are raw (the UI shows them ×1000).</summary>
public sealed class CalStage
{
    public string Kind { get; set; } = "";
    public DateTime Time { get; set; }
    public Dictionary<string, double> Values { get; set; } = new();
    /// <summary>What the instrument reported, as text (HTML removed).</summary>
    public string? Report { get; set; }
    /// <summary>The fixed RMSE limit in force (raw), if the step has one.</summary>
    public double? Limit { get; set; }
    /// <summary>The RMSE was over <see cref="Limit"/>.</summary>
    public bool OverLimit { get; set; }
    /// <summary>A value was outside the production limits (σ check against the other systems) at the time.</summary>
    public bool Alarm { get; set; }
    /// <summary>The operator chose Continue despite <see cref="OverLimit"/> / <see cref="Alarm"/>.</summary>
    public bool Continued { get; set; }
    /// <summary>The step failed (the instrument rejected it, or it could not be completed).</summary>
    public bool Failed { get; set; }
    /// <summary>The procedure was cancelled at this step.</summary>
    public bool Cancelled { get; set; }
    public string? Note { get; set; }

    /// <summary>A usable result: neither failed nor cancelled (only these serve as references).</summary>
    [JsonIgnore] public bool Usable => !Failed && !Cancelled;
}

/// <summary>Stage kinds (stored as these names) and their value names.</summary>
public static class CalStageKind
{
    public const string SpectrometerCal = "Spectrometer calibration";
    public const string StraightThrough = "Straight-through calibration";
    public const string SystemCal = "System calibration";
    public const string WvlModelFit = "Wavelength-cal fit";
    public const string FinalSystemCal = "Final system calibration";

    /// <summary>Procedure order (the history shows stages in this order).</summary>
    public static readonly string[] Order = { SpectrometerCal, StraightThrough, SystemCal, WvlModelFit, FinalSystemCal };

    /// <summary>Short labels for tables and dropdowns.</summary>
    public static string Short(string kind) => kind switch
    {
        SpectrometerCal => "Spectrometer",
        StraightThrough => "Straight-through",
        SystemCal => "System Cal",
        WvlModelFit => "Wvl-cal fit",
        FinalSystemCal => "Final System Cal",
        _ => kind,
    };

    // ---- value names ----
    public const string FitDiff = "RMSE";
    public const string OffSampleFitDiff = "Off-Sample RMSE";
    public const string PlainFitDiff = "RMSE (model)";
    public const string LineshapeFitDiff = "RMSE (lineshape fit)";

    /// <summary>An RMSE value: stored raw, shown ×1000, checked one-sided (only worse counts).</summary>
    public static bool IsFitDiff(string name) => name.StartsWith("RMSE", StringComparison.Ordinal)
                                                 || name.EndsWith("RMSE", StringComparison.Ordinal)
                                                 // older records' name for the same value
                                                 || name.StartsWith("Fit Diff", StringComparison.Ordinal)
                                                 || name.EndsWith("Fit Diff", StringComparison.Ordinal);

    /// <summary>The value's display scale: RMSEs ×1000 (the analysis RMSE scale).</summary>
    public static double Scale(string name) => IsFitDiff(name) ? 1000.0 : 1.0;

    /// <summary>Display text of a value.</summary>
    public static string Format(string name, double v)
    {
        double x = v * Scale(name);
        if (IsFitDiff(name)) return x.ToString("0.000");
        double a = Math.Abs(x);
        return a == 0 ? "0" : a >= 1000 ? x.ToString("0.0") : a >= 10 ? x.ToString("0.00") : a >= 0.01 ? x.ToString("0.0000") : x.ToString("0.000E+0");
    }
}
