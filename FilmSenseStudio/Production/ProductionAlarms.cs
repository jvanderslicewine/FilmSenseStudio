#nullable enable
using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Production;

/// <summary>
/// The PRODUCTION ALARM settings — one set for every alarm in production:
///  • σ tolerances for the production check (a value compared with the other systems): Fit Diffs are flagged
///    above mean + <see cref="FitDiffSigma"/>·σ (only a worse fit counts), every other value beyond
///    mean ± <see cref="ParamSigma"/>·σ;
///  • fixed Fit Diff limits for the Wavelength Calibration procedure's steps (raw values; shown ×1000).
/// Production policy, so an edit is NOT sticky: it applies for this session only, and every restart returns
/// to the SAVED defaults. Only <see cref="Save"/> (the Save button) changes the saved values.
/// </summary>
public static class ProductionAlarms
{
    /// <summary>Raised when a value in use changes (the views re-check live).</summary>
    public static event Action? Changed;

    // ---- σ tolerances (keys kept from the spectrometer tool, so saved values carry over) ----
    private const string FitDiffSigmaKey = "WvlCal.FitDiffToleranceSigma";
    private const string ParamSigmaKey = "WvlCal.ParamToleranceSigma";
    public const double DefaultFitDiffSigma = 2.0;
    public const double DefaultParamSigma = 3.0;

    private static double? _fitDiffSigma, _paramSigma;

    /// <summary>Fit Diff tolerance in use: flagged above mean + this many σ (a worse fit only).</summary>
    public static double FitDiffSigma
    {
        get => _fitDiffSigma ??= SavedFitDiffSigma;
        set => Set(ref _fitDiffSigma, value > 0 && double.IsFinite(value) ? value : SavedFitDiffSigma);
    }

    /// <summary>Tolerance in use for every other value: flagged beyond mean ± this many σ.</summary>
    public static double ParamSigma
    {
        get => _paramSigma ??= SavedParamSigma;
        set => Set(ref _paramSigma, value > 0 && double.IsFinite(value) ? value : SavedParamSigma);
    }

    public static double SavedFitDiffSigma => Read(FitDiffSigmaKey, DefaultFitDiffSigma);
    public static double SavedParamSigma => Read(ParamSigmaKey, DefaultParamSigma);

    /// <summary>The σ multiple for a value: Fit Diffs use <see cref="FitDiffSigma"/>.</summary>
    public static double SigmaFor(bool fitDiff) => fitDiff ? FitDiffSigma : ParamSigma;

    /// <summary>"parameters ±3σ, Fit Diff +2σ" — the current tolerances in words.</summary>
    public static string ToleranceText => $"parameters ±{ParamSigma:0.##}σ, Fit Diff +{FitDiffSigma:0.##}σ";

    // ---- fixed Fit Diff limits of the Wavelength Calibration procedure (raw) ----
    /// <summary>The steps with a fixed Fit Diff limit, and their defaults (raw; shown ×1000).</summary>
    public static readonly IReadOnlyDictionary<string, double> DefaultLimits = new Dictionary<string, double>
    {
        [CalStageKind.StraightThrough] = 0.0004,
        [CalStageKind.SystemCal] = 0.0007,
        [CalStageKind.WvlModelFit] = 0.004,
        [CalStageKind.FinalSystemCal] = 0.0007,
    };

    private static readonly Dictionary<string, double> _limits = new();

    private static string LimitKey(string kind) => "Production.FitDiffLimit." + kind;

    /// <summary>The Fit Diff limit in use for <paramref name="kind"/> (raw), or null when the step has none.</summary>
    public static double? Limit(string kind) =>
        !DefaultLimits.TryGetValue(kind, out double def) ? null
        : _limits.TryGetValue(kind, out double v) ? v : SavedLimit(kind) ?? def;

    /// <summary>Changes the limit in use (session only until <see cref="Save"/>).</summary>
    public static void SetLimit(string kind, double raw)
    {
        if (!DefaultLimits.ContainsKey(kind) || !(raw > 0) || !double.IsFinite(raw) || Limit(kind) == raw) return;
        _limits[kind] = raw;
        Changed?.Invoke();
    }

    public static double? SavedLimit(string kind) =>
        DefaultLimits.TryGetValue(kind, out double def) ? Read(LimitKey(kind), def) : null;

    /// <summary>True when any value in use differs from its saved default (they revert on restart).</summary>
    public static bool Unsaved
    {
        get
        {
            if (FitDiffSigma != SavedFitDiffSigma || ParamSigma != SavedParamSigma) return true;
            foreach (var kind in DefaultLimits.Keys)
                if (Limit(kind) != SavedLimit(kind)) return true;
            return false;
        }
    }

    /// <summary>"Fit Diff 2σ, parameters 3σ; limits ST 0.40, …" — the saved defaults in words.</summary>
    public static string SavedText
    {
        get
        {
            var parts = new List<string>();
            foreach (var kind in DefaultLimits.Keys) parts.Add($"{CalStageKind.Short(kind)} {SavedLimit(kind) * 1000:0.##}");
            return $"Fit Diff {SavedFitDiffSigma:0.##}σ, parameters {SavedParamSigma:0.##}σ; Fit Diff limits (×1000): {string.Join(", ", parts)}";
        }
    }

    /// <summary>Makes every value in use the saved default.</summary>
    public static void Save()
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            values[FitDiffSigmaKey] = FitDiffSigma;
            values[ParamSigmaKey] = ParamSigma;
            foreach (var kind in DefaultLimits.Keys) values[LimitKey(kind)] = Limit(kind);
        }
        catch (Exception ex) { Services.AppLog.Error("Production alarms: saving the settings failed", ex); }
        Changed?.Invoke();
    }

    private static void Set(ref double? field, double value)
    {
        if (field == value) return;
        field = value;
        Changed?.Invoke();
    }

    private static double Read(string key, double fallback)
    {
        try
        {
            if (Windows.Storage.ApplicationData.Current.LocalSettings.Values[key] is double d && d > 0) return d;
        }
        catch { /* unpackaged / no storage: default */ }
        return fallback;
    }
}
