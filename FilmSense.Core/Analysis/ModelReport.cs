#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Analysis;

public enum ReportCategory { FitQuality, Completeness, Sensitivity, Reliability }

/// <summary>What an Apply button does to the LIVE model (user-triggered only; the report itself
/// never mutates the model).</summary>
public enum ReportActionKind
{
    DisableFitParameter,   // ParamName: set Fit = false (insensitive / correlation-cluster member)
    EnableParameterFit,    // ParamName: set Fit = true (dispersion-ladder rung, e.g. Cauchy C / kAmp / Exp)
    ConvertCauchyToTaucLorentz,   // LayerIndex: replace the Cauchy with a band-edge oscillator model
    ConvertCauchyToOscillator,    // LayerIndex + EnergyEv: replace with an oscillator model carrying a Gaussian at the misfit
    EnableRoughness,
    RemoveRoughness,
    EnableNonUniformity,
    DisableNonUniformity,
    EnableBackside,
    DisableBackside,
    AddGrading,            // LayerIndex
    RemoveGrading,         // LayerIndex
    AddOscillator,         // LayerIndex + EnergyEv (narrow Gaussian seed)
    DisableAngleSpread,
    RefitModel,            // UI convenience for the "not converged" finding
    ResetParameter,        // ParamName: back to its default "off" state (feature off, term zeroed, oscillator off) and out of the fit
    RemoveNegativeRoughness,            // negative (unphysical) roughness: remove it
    ReplaceRoughnessWithGrading,        // LayerIndex: negative roughness → index grading of that film (higher index at the top)
    ReplaceRoughnessWithSurfaceLayer,   // Value: thickness seed (nm) — negative roughness → a thin high-index surface layer
    AddLayer,              // LayerIndex: insert position; Value: thickness (nm); Value2: Cauchy A — a layer the model may be missing
    ReplaceSubstrate,      // ParamName: library file (relative path) of the substrate that fits better
    AddDataForMsa,         // UI: append datasets of other samples/spots; film thicknesses become per-sample (MSA)
    PinEgOutsideSpectrum,  // ParamName: a Tauc-Lorentz Eg fitted below the spectrum; Value: the fixed Eg (eV) outside it
    RemoveUnphysicalOscillator,   // ParamName: strength (Amp, Drude Ep) of an unphysical oscillator (a needle, a negative strength or broadening, an undamped line in the spectrum): switch it off
    ConvertDrudeToIrPole,         // ParamName: Ep of a lossless Drude (Br at the floor): replace it with the IR pole (IRAmp = Ep²)
    SetParameterValue,            // ParamName: set to Value (its fit flag unchanged), e.g. a thickness where the fit is clearly better
    RemoveUnphysicalTerm,         // ParamName: a negative background pole or Urbach amplitude (UVAmp, IRAmp, Cauchy kAmp, FS Cauchy k633): switch it off
    RestorePhysicalValue,         // ParamName: a parameter at an unphysical position (a UV pole inside the spectrum); Value: its physical value, set and fixed
}

public sealed record ReportAction(ReportActionKind Kind, string? ParamName = null,
    int LayerIndex = -1, double EnergyEv = 0, double Value = 0, double Value2 = 0)
{
    /// <summary>Adds physics (a term, a layer, a richer dispersion, another substrate): kept only when the refit clears
    /// the add gate.</summary>
    public bool AddsComplexity => Kind is ReportActionKind.EnableParameterFit or ReportActionKind.ConvertCauchyToTaucLorentz
        or ReportActionKind.ConvertCauchyToOscillator or ReportActionKind.EnableRoughness or ReportActionKind.EnableNonUniformity
        or ReportActionKind.EnableBackside or ReportActionKind.AddGrading or ReportActionKind.AddOscillator
        or ReportActionKind.AddLayer or ReportActionKind.ReplaceSubstrate;

    /// <summary>Removes physics the data does not support: kept only when the refit costs less than the add gate.</summary>
    public bool RemovesComplexity => Kind is ReportActionKind.RemoveRoughness or ReportActionKind.DisableNonUniformity
        or ReportActionKind.DisableBackside or ReportActionKind.RemoveGrading or ReportActionKind.DisableAngleSpread
        or ReportActionKind.ResetParameter;

    /// <summary>An addition of several parameters (an oscillator, a layer, a new dispersion model): the stricter gate.</summary>
    public bool AddsSeveralParameters => Kind is ReportActionKind.AddOscillator or ReportActionKind.AddLayer
        or ReportActionKind.ConvertCauchyToTaucLorentz or ReportActionKind.ConvertCauchyToOscillator;

    /// <summary>What auto-correct may apply on its own: never a parameter frozen at its fitted value, never new data.</summary>
    public bool AutoApplicable => IsPhysicalityFix || AddsComplexity || RemovesComplexity;

    /// <summary>Corrections of an unphysical model: auto-correct applies them first and never rolls them back for a
    /// worse score (a better-looking but unphysical model is not a better model).</summary>
    public bool IsPhysicalityFix => Kind is ReportActionKind.RemoveNegativeRoughness
        or ReportActionKind.ReplaceRoughnessWithGrading or ReportActionKind.ReplaceRoughnessWithSurfaceLayer
        or ReportActionKind.PinEgOutsideSpectrum or ReportActionKind.RemoveUnphysicalOscillator
        or ReportActionKind.ConvertDrudeToIrPole or ReportActionKind.RemoveUnphysicalTerm or ReportActionKind.RestorePhysicalValue;
}

/// <summary>One report finding. Severity: 0 = info, 1 = warning, 2 = severe. A null Action means
/// informational (no one-click fix).</summary>
public sealed record ModelFinding(ReportCategory Category, int Severity,
    string Title, string Detail, ReportAction? Action)
{
    /// <summary>The measured value behind the finding, in a few words ("RMSE 6.21 → 3.90 (−37 %)", "n·d = 9.8 nm"),
    /// shown in the grading criteria. Null when the title says it all.</summary>
    public string? Measured { get; init; }
}

/// <summary>
/// One grading criterion as the report shows it: what was measured, what each grade requires, and the best grade the
/// criterion allows (<see cref="Cap"/> "A" = met). The model's grade is the WORST cap over all criteria — no averaging,
/// no hidden terms (see <see cref="ModelReportMath.GradingMethod"/>).
/// </summary>
/// <param name="Criterion">"Fit quality", "Thickness precision — SiNx".</param>
/// <param name="Measured">The value found for this model ("RMSE 1.83", "±0.9 nm", "none").</param>
/// <param name="Requirement">The limits per grade ("A: < 4.0 · D: < 12.0 · F: ≥ 12.0").</param>
/// <param name="Cap">The best grade this criterion allows: "A" (met) to "F".</param>
/// <param name="Info">How it is measured and why it matters (the row's info button).</param>
public sealed record GradeCheck(string Criterion, string Measured, string Requirement, string Cap, string Info = "")
{
    public bool Passed => Cap == "A";

    /// <summary>Not evaluated for this model (no AI candidates for this data; tests not needed at the noise floor):
    /// shown greyed, never limits the grade.</summary>
    public bool NotApplicable { get; init; }

    /// <summary>Extra lines under the row (the alternative models, the correlated pairs).</summary>
    public IReadOnlyList<string>? Notes { get; init; }

    /// <summary>The one-click fix of the finding behind a failed criterion, when it has one.</summary>
    public ReportAction? Action { get; init; }
}

public sealed record CategoryResult(ReportCategory Category, int Score, string Summary);

/// <summary>Monte Carlo range of one film's optical constants: parameter sets drawn from the fit's covariance (error bars
/// with their correlations), n and k computed for each; the 5th-95th percentile band (90 %) per wavelength.</summary>
public sealed record NkBand(string Layer, double[] Wavelengths, double[] N, double[] NLo, double[] NHi,
    double[] K, double[] KLo, double[] KHi, double N633, double N633Lo, double N633Hi, int Draws);

/// <summary>RMSE against a film's thickness with every other parameter refit at each fixed thickness. The thickness
/// range is where the RMSE stays within 10 % of its minimum (RangeOpenLo/Hi: still inside at the scan's end).</summary>
public sealed record ThicknessScan(string Layer, double[] Thickness, double[] Mse, double BestThickness,
    double RangeLo, double RangeHi, bool RangeOpenLo = false, bool RangeOpenHi = false,
    double[] N633 = null, double[] K633 = null)
{
    /// <summary>Spread of n (or k) at 633 nm over the scan points inside the thickness range (RMSE within 10 % of
    /// its minimum): the index range the data allows, nonlinear. (NaN, NaN) without per-point n,k.</summary>
    public (double Lo, double Hi) RangeOf(double[] v)
    {
        if (v == null) return (double.NaN, double.NaN);
        double level = ModelReportMath.RangeRmseLevel * Mse.Min();
        var inside = Enumerable.Range(0, Mse.Length).Where(i => Mse[i] <= level && double.IsFinite(v[i])).Select(i => v[i]).ToList();
        return inside.Count == 0 ? (double.NaN, double.NaN) : (inside.Min(), inside.Max());
    }
}

/// <summary>One line of the report's short summary (severity as for findings), with an optional one-click fix.</summary>
public sealed record ReportBullet(int Severity, string Text, ReportAction? Action = null, string? Info = null);

/// <summary>Per-fit-parameter diagnostics table (value, 1σ, sensitivity, worst correlation).</summary>
public sealed record ParamDiagnostic(string Name, double Value, double Sigma,
    double SensitivityMse, double SensitivityRatio, double WorstAbsRho, string? WorstRhoPartner);

/// <summary>
/// The one-click model assessment: a 0-100 score with four category scores, plain-language
/// findings (each optionally carrying a one-click fix), and the numbers behind them.
/// <see cref="NoiseFloorFromData"/> distinguishes a MEASURED noise floor (dense spectra) from the
/// ASSUMED absolute bands used for sparse FS-4/FS-8 data.
/// </summary>
public sealed record ModelReport(
    int Score, string Verdict,
    CategoryResult FitQuality, CategoryResult Completeness,
    CategoryResult Sensitivity, CategoryResult Reliability,
    IReadOnlyList<ModelFinding> Findings,
    IReadOnlyList<ParamDiagnostic> Parameters,
    double StartMse, double ConvergedMse,
    double NoiseFloorMse, double EffectiveFloorMse, bool NoiseFloorFromData,
    string Grade = "", IReadOnlyList<ReportBullet>? Summary = null,
    string Recommendation = "", bool NewModelAdvised = false,
    IReadOnlyList<NkBand>? NkBands = null, IReadOnlyList<ThicknessScan>? ThicknessScans = null)
{
    /// <summary>Multi-sample fits: each sample evaluated on its own (null for a single sample).</summary>
    public IReadOnlyList<SampleReport>? PerSample { get; init; }

    /// <summary>Multi-sample fit whose films' optics are all shared: the combined report (its index band) is the one to
    /// show first — the per-sample evaluations have no optics of their own.</summary>
    public bool PreferCombined { get; init; }

    /// <summary>Every grading criterion with its measured value, limits and the grade it allows; the grade is the worst
    /// <see cref="GradeCheck.Cap"/>. Null for reports made before the criteria existed.</summary>
    public IReadOnlyList<GradeCheck>? Checks { get; init; }

    /// <summary>The criteria that set the grade, in a sentence ("Limited to B by: Thickness precision — SiNx; Alternative
    /// structures."), or "All criteria met." for an A.</summary>
    public string GradeBasis { get; init; } = "";

    /// <summary>The thickness and index of each film with its 90 % range, as a table ("Layer\t30.2 ± 0.9 nm   n(633) …"):
    /// the result the user reads off the model. Null without a thickness scan.</summary>
    public string? ResultTable { get; init; }

    /// <summary>The structure of the models the report was made on (layer make-up and parameter keys): its actions are
    /// refused once the model's structure differs (AnalysisSession.IsReportCurrent). Null: not checked.</summary>
    public string? ModelStamp { get; init; }
}

/// <summary>One model the AI fit tried: its class, final RMSE, Occam level and whether it was the pick.</summary>
public sealed record AiAlternative(string Model, double FitDiff, int Level, bool Picked,
    double Thickness = double.NaN, double N633 = double.NaN);

/// <summary>One sample of a multi-sample analysis, evaluated on its own.</summary>
public sealed record SampleReport(string Label, ModelReport Report)
{
    /// <summary>The analysis's own sample the report is of: its actions apply to this sample's model.</summary>
    public FilmSenseStudio.Data.SampleEntry? Source { get; init; }
}

/// <summary>One auto-correct attempt: the change, the RMSE and fit-parameter count before and after its refit, and
/// whether it was kept (a rejected change is rolled back).</summary>
/// <summary>The multi-sample parameter search: the parameters made per sample (besides thickness) and the joint Fit
/// Diff before and after.</summary>
public sealed record MsaSearchResult(IReadOnlyList<string> Added, double MseBefore, double MseAfter);

public sealed record CorrectionRound(int Round, string AppliedTitle, ReportAction Action,
    int ScoreBefore, int ScoreAfter, double MseAfter,
    double MseBefore = double.NaN, int ParamsBefore = 0, int ParamsAfter = 0, bool Kept = true);

/// <summary>
/// Result of the automated correction loop (report → apply a fix → re-fit → keep it only when the RMSE says so →
/// re-assess, repeated). <see cref="RevertedLastRound"/> is true when any attempted change was rolled back.
/// </summary>
public sealed record ModelCorrectionResult(int InitialScore, int FinalScore, ModelReport FinalReport,
    IReadOnlyList<CorrectionRound> Rounds, bool RevertedLastRound);

/// <summary>
/// The Model Report's scoring math — pure static functions so every constant and curve is
/// unit-testable in the fwdtest harness without a session. All thresholds live here as named
/// consts with their justifications; calibrating the report against reference films later is a
/// constants-only change.
/// </summary>
public static class ModelReportMath
{
    // ---- noise floor ----------------------------------------------------

    /// <summary>Minimum wavelength count for a MEASURED noise floor. Below this, the second
    /// differences are dominated by real spectral curvature (fringes) and the MAD sample is too
    /// small — FS-4/FS-8 data (4-8 wavelengths) always takes the assumed-floor path.</summary>
    public const int DenseMinWavelengths = 25;

    /// <summary>Irreducible systematic floor on the ×1000 RMSE scale (1e-3 RMS in N/C/S):
    /// calibration/angle/window systematics no model should be judged against. Added in
    /// quadrature so a very quiet instrument cannot turn an absolutely excellent fit into a
    /// "poor" noise ratio.</summary>
    public const double SystematicFloorMse = 1.0;

    /// <summary>
    /// Robust per-channel noise sigma via the MAD of second differences (the
    /// AutoOscillatorBuilder recipe generalized to any spectrum): for evenly-behaved noise,
    /// d2 = y[i+1] − 2y[i] + y[i−1] has variance 6σ², and the MAD rejects real spectral
    /// structure as outliers. Returns 0 when there are too few points to say anything.
    /// </summary>
    public static double EstimateChannelNoise(double[] y)
    {
        if (y == null || y.Length < 10) return 0;

        var d2 = new List<double>(y.Length - 2);
        for (int i = 1; i < y.Length - 1; i++)
            d2.Add(y[i + 1] - 2 * y[i] + y[i - 1]);
        if (d2.Count < 8) return 0;

        double med = Median(d2);
        var absDev = d2.Select(v => Math.Abs(v - med)).ToList();
        return 1.4826 * Median(absDev) / Math.Sqrt(6.0);
    }

    private static double Median(List<double> xs)
    {
        if (xs.Count == 0) return 0;
        var s = xs.OrderBy(x => x).ToList();
        int n = s.Count;
        return (n & 1) == 1 ? s[n / 2] : 0.5 * (s[n / 2 - 1] + s[n / 2]);
    }

    /// <summary>Combines per-(sample,angle,channel) sigmas into one floor on the ×1000 RMSE
    /// scale: floor² = weighted mean of σ² (weights = sample fit weights, matching OptimizeMSA's
    /// ReportMse normalization; pass weight 1 per entry for single-sample).</summary>
    public static double CombineFloors(IReadOnlyList<(double Sigma, double Weight)> channelSigmas)
    {
        double num = 0, den = 0;
        foreach (var (sigma, w) in channelSigmas)
        {
            if (sigma <= 0 || w <= 0) continue;
            num += w * sigma * sigma;
            den += w;
        }

        return den > 0 ? 1000.0 * Math.Sqrt(num / den) : 0;
    }

    /// <summary>floor clamped to the achieved fit (an estimate ABOVE the fit is curvature
    /// contamination, never flattery) then combined in quadrature with the systematic floor.</summary>
    public static double EffectiveFloor(double noiseFloorMse, double convergedMse)
    {
        double f = Math.Min(Math.Max(0, noiseFloorMse), Math.Max(0, convergedMse));
        return Math.Sqrt(f * f + SystematicFloorMse * SystematicFloorMse);
    }

    // ---- fit-quality score ----------------------------------------------

    // Dense path: Q = ConvergedMse / EffectiveFloor. Reduced-chi² logic: a correct model on
    // honest noise sits at Q ≈ 1; the MAD floor itself is ±20-30% uncertain (hence 1.5 still 90);
    // Q = 3 is 9× the noise variance (real but small model error); Q = 6 misses visible
    // structure; beyond ~12 the model explains qualitatively less than the data contains.
    private static readonly (double X, double S)[] DenseKnots =
        { (1.0, 100), (1.5, 90), (3.0, 75), (6.0, 50), (12.0, 25), (30.0, 0) };

    // Sparse path (no measured floor): absolute RMSE bands anchored in this codebase's own
    // conventions — the misfit-refine revert band treats ≈4 as acceptable (→ ≈78 here), the
    // extraction targets a "clean ~3" hand-fit model (→ ≈82), and 28-45 results are treated as
    // clearly deficient (→ ≤35). Sparse data cannot resolve small systematic misfit, so the
    // "fair" band is deliberately wide.
    private static readonly (double X, double S)[] SparseKnots =
        { (1.0, 100), (2.0, 90), (5.0, 75), (15.0, 50), (40.0, 25), (100.0, 0) };

    /// <summary>Piecewise-linear in ln(x) through the knots — continuous and strictly monotone
    /// decreasing, so ANY RMSE improvement raises the score.</summary>
    public static int ScoreFitQuality(double convergedMse, double effectiveFloorMse, bool dense)
    {
        var knots = dense ? DenseKnots : SparseKnots;
        double x = dense
            ? convergedMse / Math.Max(1e-9, effectiveFloorMse)
            : convergedMse;

        if (x <= knots[0].X) return (int)Math.Round(knots[0].S);
        if (x >= knots[^1].X) return (int)Math.Round(knots[^1].S);

        for (int i = 1; i < knots.Length; i++)
        {
            if (x > knots[i].X) continue;
            double t = (Math.Log(x) - Math.Log(knots[i - 1].X)) / (Math.Log(knots[i].X) - Math.Log(knots[i - 1].X));
            return (int)Math.Round(knots[i - 1].S + t * (knots[i].S - knots[i - 1].S));
        }

        return 0;
    }

    // ---- sensitivity ----------------------------------------------------

    /// <summary>Plausible-move fraction of a parameter's value (how wrong could it plausibly be).</summary>
    public const double PlausibleMoveFraction = 0.1;

    /// <summary>Plausible move for a zero-valued parameter: a fraction of its bounds span
    /// (heuristic — flagged in finding text).</summary>
    public const double ZeroValueRangeFraction = 0.02;

    /// <summary>Sensitivity ratio below which the data cannot see the parameter (severe).</summary>
    public const double InsensitiveRatio = 1.0;

    /// <summary>Sensitivity ratio below which the parameter is only weakly determined (warn).</summary>
    public const double WeakRatio = 3.0;

    /// <summary>The "plausible move" Δ for a parameter: 10% of |value| (or 2% of the bounds span
    /// at exactly zero), clamped so value ± Δ stays inside the larger feasible side of the bounds.</summary>
    public static double PlausibleMove(double value, double min, double max)
    {
        double d = Math.Abs(value) > 0
            ? PlausibleMoveFraction * Math.Abs(value)
            : ZeroValueRangeFraction * Math.Max(0, max - min);
        if (d <= 0) return 0;

        double room = Math.Max(max - value, value - min);   // larger feasible side
        return room > 0 ? Math.Min(d, room) : d;
    }

    // ---- category scoring from findings ---------------------------------

    /// <summary>Per-category penalties (severe, warn) — chosen so a single severe finding lands a
    /// category visibly in the "problem" band without zeroing it.</summary>
    public static int ScoreCategoryFromFindings(ReportCategory cat, IEnumerable<ModelFinding> findings)
    {
        (int severePen, int warnPen) = cat switch
        {
            ReportCategory.Completeness => (35, 15),
            ReportCategory.Sensitivity => (25, 10),
            ReportCategory.Reliability => (30, 10),
            _ => (0, 0),
        };

        int severe = 0, warn = 0;
        foreach (var f in findings)
        {
            if (f.Category != cat) continue;
            if (f.Severity >= 2) severe++;
            else if (f.Severity == 1) warn++;
        }

        return Math.Max(0, 100 - severePen * severe - warnPen * warn);
    }

    // ---- overall composition --------------------------------------------

    public const double WeightFitQuality = 0.40;
    public const double WeightCompleteness = 0.20;   // missing physics already bleeds into FitQuality
    public const double WeightSensitivity = 0.15;
    public const double WeightReliability = 0.25;    // rho=1 twins can hide behind a perfect MSE

    /// <summary>
    /// Overall = min(weighted average, worst category + 35, severity cap). The severity cap makes
    /// the number honest: ONE severe finding caps the model at 65 ("usable with caveats") no
    /// matter how good the fit; two or more cap at 45. Monotone: every finding penalizes exactly
    /// one category (and, if severe, the cap), so fixing a finding can never lower the score.
    /// Any warning caps at 84: grade A means nothing is left to check.
    /// </summary>
    public static int ComposeOverall(int fitQuality, int completeness, int sensitivity, int reliability,
        int severeFindingCount, int warningCount = 0)
    {
        double weighted = WeightFitQuality * fitQuality + WeightCompleteness * completeness
                        + WeightSensitivity * sensitivity + WeightReliability * reliability;
        int minCat = Math.Min(Math.Min(fitQuality, completeness), Math.Min(sensitivity, reliability));
        int sevCap = severeFindingCount switch { 0 => warningCount > 0 ? 84 : 100, 1 => 65, _ => 45 };
        return (int)Math.Round(Math.Max(0, Math.Min(weighted, Math.Min(minCat + 35, sevCap))));
    }

    /// <summary>Letter grade for a score.</summary>
    public static string GradeFor(int score) => score switch
    {
        >= 85 => "A",
        >= 70 => "B",
        >= 55 => "C",
        >= 40 => "D",
        _ => "F",
    };

    /// <summary>One-line verdict for a grade: how likely a better model exists.</summary>
    public static string VerdictFor(string grade) => grade switch
    {
        "A" => "Excellent agreement; parameters well determined.",
        "B" => "Good agreement; minor correlation or ambiguity.",
        "C" => "Good agreement; significant correlation or ambiguity.",
        "D" => "Marginal agreement; the model requires revision.",
        _ => "Poor agreement; the model structure is inadequate.",
    };

    /// <summary>Score range of each grade (the numeric score is kept inside its grade).</summary>
    public static (int Lo, int Hi) ScoreRange(string grade) => grade switch
    {
        "A" => (85, 100),
        "B" => (70, 84),
        "C" => (55, 69),
        "D" => (40, 54),
        _ => (0, 39),
    };

    /// <summary>Worse of two grades.</summary>
    public static string Worse(string a, string b) => string.CompareOrdinal(a, b) >= 0 ? a : b;

    // ---- error bars (a value should be at least 10x its 90 % error bar) ----

    /// <summary>|value| / error bar at or above which a parameter is well determined.</summary>
    public const double WellDeterminedRatio = 10.0;

    /// <summary>|value| / error bar below which the data cannot tell the parameter from zero (not determined).</summary>
    public const double DeterminedRatio = 2.0;

    /// <summary>|ρ| at or above which two parameters are exactly degenerate: the pseudo-inverse then reports small,
    /// meaningless error bars, so the pair counts as not determined whatever its error bars say. (A film's thickness
    /// and index correlate at 0.98-0.99 and are often both well determined; correlation below this is no gate.)</summary>
    public const double DegenerateRho = 0.999;

    /// <summary>|value| / 90 % error bar; 0 when the error is zero (a column the fit dropped), +inf when unknown.</summary>
    public static double ErrorRatio(double value, double error)
    {
        if (double.IsNaN(error)) return double.PositiveInfinity;
        if (!(error > 0)) return 0;
        return Math.Abs(value) / error;
    }

    // ---- fit bands ----

    public enum FitBand { Good, Fair, Poor }

    /// <summary>Good / fair / poor fit: dense data against the measured floor (Q below 2, below 6), sparse data on the
    /// absolute RMSE scale (below 4, below 12 — the 75 and ~55 points of the sparse score curve).</summary>
    public static FitBand BandFor(double convergedMse, double effectiveFloorMse, bool dense)
    {
        double x = dense ? convergedMse / Math.Max(1e-9, effectiveFloorMse) : convergedMse;
        (double good, double fair) = dense ? (2.0, 6.0) : (4.0, 12.0);
        return x < good ? FitBand.Good : x < fair ? FitBand.Fair : FitBand.Poor;
    }

    // ---- auto-correct acceptance (on the refit RMSE, never on the score) ----

    /// <summary>An addition is kept when its refit clears the add gate (as the probes).</summary>
    public static bool AddAccepted(double beforeMse, double afterMse, bool severalParameters = false)
        => ProbePasses(beforeMse, afterMse, severalParameters);

    /// <summary>A removal is kept when the term cut the RMSE by less than the add gate: it would not have been
    /// added (1 − with/without &lt; 25 %, the AI ladder's "needed" test).</summary>
    public static bool RemovalAccepted(double beforeMse, double afterMse)
        => double.IsFinite(afterMse) && 1.0 - beforeMse / Math.Max(1e-12, afterMse) < ProbeAddGate;

    // ---- probe gates: the AI ladder's, on the RMSE itself ----------------

    /// <summary>RMSE cut an added one-parameter complexity must deliver (25 %, the AI ladder's add gate).</summary>
    public const double ProbeAddGate = 0.25;

    /// <summary>RMSE cut a several-parameter addition must deliver — an oscillator, a layer, a new dispersion model
    /// (50 %, the AI ladder's pair gate).</summary>
    public const double ProbeMultiGate = 0.50;

    /// <summary>Minimum absolute RMSE gain for an add-probe (guards near-zero baselines).</summary>
    public const double ProbeMinAbsGain = 0.02;

    /// <summary>RMSE a REMOVAL may cost and still brand the complexity unjustified (5 %, the AI ladder's). The
    /// 25 %-to-add vs 5 %-to-remove asymmetry is deliberate hysteresis: a complexity that just passed the add gate is
    /// never flagged for removal on the re-run.</summary>
    public const double OccamRemoveGate = 0.05;

    /// <summary>RMSE cut at which an add-probe finding becomes SEVERE.</summary>
    public const double ProbeSevereCut = 0.50;

    /// <summary>Add-probe pass test.</summary>
    public static bool ProbePasses(double baseMse, double probedMse, bool severalParameters = false)
        => probedMse <= baseMse * (1.0 - (severalParameters ? ProbeMultiGate : ProbeAddGate))
           && baseMse - probedMse >= ProbeMinAbsGain;

    /// <summary>True when the probe's RMSE cut reaches the severe band.</summary>
    public static bool ProbeSevere(double baseMse, double probedMse)
        => baseMse > 0 && 1.0 - probedMse / baseMse >= ProbeSevereCut;

    /// <summary>Occam test: removal is "free" (complexity unjustified) when it costs at most 5 % RMSE.</summary>
    public static bool RemovalIsFree(double baseMse, double removedMse)
        => removedMse <= baseMse * (1.0 + OccamRemoveGate);

    /// <summary>Sparse data (FS-4/FS-8) has no measured floor: at or below this RMSE (the sparse score's 90 point)
    /// the fit is within the instrument's accuracy, and an added oscillator or layer would fit noise.</summary>
    public const double SparseFloorMse = 2.0;

    /// <summary>At ≤1.5× the measured noise floor (dense) or ≤ <see cref="SparseFloorMse"/> (sparse) the fit already
    /// explains everything the data can resolve — added physics would fit noise.</summary>
    public static bool AtNoiseFloor(double convergedMse, double effectiveFloorMse, bool dense)
        => dense ? convergedMse <= DenseNoiseFloorFactor * effectiveFloorMse : convergedMse <= SparseFloorMse;

    // ---- grading constants (the report's rules; GradingMethod describes them from these values) ----

    /// <summary>Fit bands. Sparse data: good below 4, fair below 12 (× the sample's scale). Dense data: RMSE / noise
    /// floor good below 2, fair below 6.</summary>
    public const double SparseGood = 4.0, SparseFair = 12.0, DenseGood = 2.0, DenseFair = 6.0;

    /// <summary>Dense data is at its noise floor at ≤ this × the floor.</summary>
    public const double DenseNoiseFloorFactor = 1.5;

    /// <summary>Sparse data: the RMSE a good model reaches grows with film thickness: E = max(0.5, 0.01 × d nm); the
    /// fit bands scale by max(1, E / 2), and by 1.5 on a transparent substrate or with backside reflection.</summary>
    public const double ExpectedRmsePerNm = 0.01, ExpectedRmseMin = 0.5, GlassRmseFactor = 1.5;

    /// <summary>A multi-sample fit is judged on min(joint, max(alone, joint / 4)): it may reach 4× the samples' own
    /// RMSE before it counts against it (shared optics cannot follow real sample-to-sample differences).</summary>
    public const double MsaRmseFlex = 4.0;

    /// <summary>Thickness range: the thicknesses whose refit RMSE is within 10 % of the minimum.</summary>
    public const double RangeRmseLevel = 1.10;

    /// <summary>Thickness and index precision limits (half-widths of the 90 % range): grade A needs the tight limit,
    /// B the loose one; beyond it C. Absorbing films (k at 633 nm above 0.5) trade thickness against n and k and get
    /// looser limits.</summary>
    public const double TightPct = 0.02, TightNm = 0.3, TightN = 0.02, LoosePct = 0.05, LooseNm = 1.0, LooseN = 0.05;
    public const double AbsorbingTightPct = 0.05, AbsorbingTightNm = 0.5, AbsorbingTightN = 0.05;
    public const double AbsorbingLoosePct = 0.15, AbsorbingLooseNm = 1.5, AbsorbingLooseN = 0.10;
    public const double AbsorbingK633 = 0.5;

    /// <summary>An AI candidate "fits comparably" within this factor of the model's RMSE.</summary>
    public const double AlternativeRmseFactor = 1.25;

    /// <summary>Two models give the same result when their total film thickness agrees within max(3 %, 1.5 nm) and the
    /// thickest film's n at 633 nm within 0.03.</summary>
    public const double SameAnswerPct = 0.03, SameAnswerNm = 1.5, SameAnswerN = 0.03;

    /// <summary>A transparent top film (k below 0.001 everywhere) with optical thickness n·d below 15 nm cannot have its
    /// index fitted.</summary>
    public const double ThinFilmMaxK = 1e-3, ThinFilmOpticalNm = 15.0;

    /// <summary>An oscillator broadening below 0.02 eV is a needle no LED resolves.</summary>
    public const double NeedleBroadeningEv = 0.02;

    // ---- physical validity (PhysicalityCheck): negative absorption, negative terms, Kramers-Kronig ----

    /// <summary>Negative absorption fails below κ = ε₂/(2|N|) = −0.001 (as <see cref="ThinFilmMaxK"/>): in a 50 nm film
    /// that is under 0.2 % gain, below what the data resolves; rounding sits far below it.</summary>
    public const double NegativeKFail = 1e-3;

    /// <summary>Tabulated n,k is input data: it fails only below κ −0.01 (the library AlGaAs interpolation artefact,
    /// −0.0031, must not cap); between the two limits a note.</summary>
    public const double TableNegativeKFail = 1e-2;

    /// <summary>A negative index fails below −0.001 (a lossless region legitimately has n = 0).</summary>
    public const double NegativeNFail = 1e-3;

    /// <summary>A negative term counts when it changes N by more than this anywhere in the measured range (2–5× the FS-8
    /// index precision): a Gaussian −0.2 at 6 eV gives 0.0105 and counts, −0.02 gives 0.0010 (a note).</summary>
    public const double NegativeTermIndex = 0.005;

    /// <summary>Kramers-Kronig: L (index units) above 0.01 fails, above 0.005 is a note. 3.6× the largest passing value
    /// of the 76 AI models (0.0028) and 3× the worst numerical value on KK-consistent edge-band models (0.0034); half of
    /// the A-grade index precision limit.</summary>
    public const double KkFailIndex = 0.01, KkNoteIndex = 0.005;

    /// <summary>The Kramers-Kronig grid: step = narrowest feature / 6, within 0.001–0.005 eV, with 200–2000 measured nodes.
    /// Halving the step changes L by ≤ 1e-5 on FS-8 and ≤ 4e-4 on 190–1700 nm. A term narrower than 4 steps is not
    /// checked.</summary>
    public const double KkStepEv = 0.005, KkMinStepEv = 0.001, KkStepsPerWidth = 6;

    /// <summary>The Kramers-Kronig grid's measured nodes: at least 200, at most 2000 (≤ ~5 ms per material).</summary>
    public const int KkMinNodes = 200, KkMaxNodes = 2000;

    /// <summary>Support (eV) of the closed-form edge pieces that carry ε₂'s value and slope at the window edges (capped at
    /// a quarter of the range): C¹ matching takes edge-band noise from 0.031–0.039 to 0.0029–0.0034.</summary>
    public const double KkEdgePieceEv = 0.1;

    /// <summary>|N| is floored at 0.1 in the Kramers-Kronig weights (near ε ≈ 0 a quadrature residue would otherwise read
    /// as √δε of index); the bound stays a lower bound.</summary>
    public const double KkIndexFloor = 0.1;

    /// <summary>A Kramers-Kronig B-spline is exact only inside its node range: its nodes must cover the measured span
    /// by this much (eV).</summary>
    public const double KkNodeCoverEv = 0.05;

    /// <summary>Within this of a Tauc-Lorentz Eg (eV) its ε is taken on the line between Eg ∓ this: the closed form is
    /// wrong within ~1e-4 eV of Eg.</summary>
    public const double TlGapGuardEv = 1e-3;

    /// <summary>κ below this at both nodes of the failing pair: the message says the film does not absorb there.</summary>
    public const double TransparentKappa = 0.005;

    /// <summary>A UV pole found inside the spectrum is moved this far (eV) outside it (the AI's UV-pole clearance).</summary>
    public const double PoleClearanceEv = 0.5;

    /// <summary>Mean measured depolarization at or above 3 % means the light is depolarized.</summary>
    public const double DepolarizedFraction = 0.03;

    /// <summary>A fitted Urbach tail reaching k above 0.05 at the UV edge is real band-edge absorption.</summary>
    public const double LargeUrbachK = 0.05;

    /// <summary>Recorded Markov-chain steps of the index band's confidence estimate (see the band's description).</summary>
    public const int MonteCarloDraws = 1600;

    /// <summary>A fraction as a percentage in the report's style: 0.25 → "25 %".</summary>
    public static string Pct(double fraction) => $"{fraction * 100:0.#} %";

    /// <summary>Thickness and index precision limits for a film: (tight ± nm, loose ± nm, tight ± n, loose ± n).</summary>
    public static (double TightNm, double LooseNm, double TightN, double LooseN) PrecisionLimits(double thicknessNm, bool absorbing)
        => absorbing
            ? (Math.Max(AbsorbingTightPct * thicknessNm, AbsorbingTightNm), Math.Max(AbsorbingLoosePct * thicknessNm, AbsorbingLooseNm), AbsorbingTightN, AbsorbingLooseN)
            : (Math.Max(TightPct * thicknessNm, TightNm), Math.Max(LoosePct * thicknessNm, LooseNm), TightN, LooseN);

    /// <summary>The fit bands' scale for sparse data (see <see cref="ExpectedRmsePerNm"/>).</summary>
    public static double SparseBandScale(double totalFilmNm, bool glass)
    {
        double expected = double.IsFinite(totalFilmNm) ? Math.Max(ExpectedRmseMin, ExpectedRmsePerNm * totalFilmNm) : ExpectedRmseMin;
        return Math.Max(1, expected / 2) * (glass ? GlassRmseFactor : 1);
    }

    /// <summary>
    /// How the grade is determined, section by section, written from the constants above (the dialog's "How the grade
    /// is determined" and the copied report show it): the grade is the worst grade any criterion allows.
    /// </summary>
    public static IReadOnlyList<(string Title, string Text)> GradingMethod => new (string, string)[]
    {
        ("The grade",
            "Every criterion below allows a best grade. The model's grade is the LOWEST of them: one criterion is enough " +
            "to lower it, and nothing is averaged.\n" +
            "A  good model; no adjustment needed.\n" +
            "B  good model; minor ambiguity (moderate precision, one alternative structure, a removable term, a parameter at its limit).\n" +
            "C  good fit, but the result is weakly determined or the structure is ambiguous.\n" +
            "D  marginal fit, unphysical values, or a tested change improves the fit substantially.\n" +
            "F  poor fit: the layer structure must change."),
        ("RMSE",
            "RMSE = 1000 × √( Σ (ΔN² + ΔC² + ΔS²) / (3 · Nλ · Nθ) ): the root-mean-square difference between measured and " +
            "modelled N, C and S over all wavelengths (Nλ) and angles (Nθ), scaled ×1000 (0.222 = an RMS difference of " +
            "0.000222). Depolarization joins the sum when it is fitted."),
        ("Fit quality → D or F",
            $"Sparse data (fewer than {DenseMinWavelengths} wavelengths, FS-4/FS-8): good when RMSE < {SparseGood:0}·s, fair when " +
            $"< {SparseFair:0}·s, else poor. s = max(1, E/2), ×{GlassRmseFactor} on a transparent substrate or with backside reflection; " +
            $"E = max({ExpectedRmseMin}, {ExpectedRmsePerNm} × total film thickness in nm) is the RMSE a good model of the sample " +
            "reaches (thick films fringe densely and show every small spectral error).\n" +
            $"Dense data: Q = RMSE / F; good when Q < {DenseGood:0}, fair when Q < {DenseFair:0}. F = √(min(Fm, RMSE)² + {SystematicFloorMse:0}²), " +
            "Fm = 1000·√(mean σ²), each channel's σ = 1.4826 · MAD(second differences) / √6.\n" +
            $"Multi-sample fits are judged on min(RMSE, max(RMSE alone, RMSE / {MsaRmseFlex:0})), RMSE alone = the RMS of each sample fitted on its own.\n" +
            "Fair → D. Poor → F."),
        ("Physical validity → D",
            "Every film's optical constants are checked, including each material inside it (a graded film's host and its " +
            "lowest-index slice, both axes of an anisotropic film, EMA constituents) and the substrate when its optical " +
            "constants are fitted.\n" +
            $"1. Negative absorption: ε₂/(2|N|) below −{NegativeKFail} (tabulated n,k: −{TableNegativeKFail}), or n below −{NegativeNFail}, " +
            "anywhere the data samples the film, LED bands included. An oscillator layer's ε₂ is the sum of its terms with their " +
            "signs (its displayed k hides gain).\n" +
            "2. Negative oscillators: a Lorentz Amp or Br below 0; a Gaussian or Tauc-Lorentz Amp·En below 0; a Tauc-Lorentz Br " +
            "or Eg below 0; a negative UV or IR pole or Urbach amplitude (kAmp, k633); a pole or undamped line inside the sampled " +
            $"range; an EMA fraction outside 0–100 %. It counts when it changes N by more than {NegativeTermIndex} in the measured " +
            "range, or causes negative absorption.\n" +
            "3. Kramers-Kronig: R = ε₁ − 1 − KK[ε₂], the transform taken over the measured range only, so nothing is assumed " +
            "about absorption outside it. Whatever that absorption is, it adds to R only terms that rise with photon energy E, " +
            $"and E²·R rises too. L = the smallest change of N (ε₂ held fixed) that makes R and E²·R non-decreasing; L > {KkFailIndex} " +
            "→ D (for a graded film's slice, what the grading adds). Oscillator films whose terms are all physical with ε∞ ≥ 1, " +
            "and Kramers-Kronig B-splines with ε∞ ≥ 1, pass exactly; tabulated n,k is not tested.\n" +
            "An index below 1 is not a failure in itself: next to an absorption band, in a metal and above a plasma edge it is " +
            "physical; where the film does not absorb it fails test 3 unless n rises steeply with photon energy. ε∞ below 1 " +
            "counts only through test 3.\n" +
            $"Also D: negative roughness, an oscillator narrower than {NeedleBroadeningEv} eV (a needle no LED resolves), an " +
            "undamped (lossless) Drude term."),
        ("Tested model changes → C or D",
            "Each candidate change is added to a copy of the model and everything is refit: the Cauchy C term, Urbach " +
            "absorption (kAmp, its exponent), surface roughness, thickness non-uniformity, backside reflection, index grading; " +
            "on a fair or poor fit also a missing layer (at the substrate, on top), the other library substrates and a free " +
            $"substrate index. A change qualifies when it lowers the RMSE by ≥ {Pct(ProbeAddGate)} (≥ {Pct(ProbeMultiGate)} for a change of " +
            $"several parameters: a layer, an oscillator, a new dispersion model) and by at least {ProbeMinAbsGain}. " +
            $"A qualifying change → C; a cut ≥ {Pct(ProbeSevereCut)} → D. Skipped when the fit is already at the noise floor " +
            $"(sparse RMSE ≤ {SparseFloorMse:0.0}·s, dense ≤ {DenseNoiseFloorFactor}·F): added terms would only fit noise."),
        ("Structure uniqueness → B or C",
            $"The AI fit's other candidate models for the same data that fit within {AlternativeRmseFactor}× this model's RMSE AND give a " +
            $"different result: total film thickness differing by more than max({Pct(SameAnswerPct)}, {SameAnswerNm} nm), or the thickest " +
            $"film's n(633) by more than {SameAnswerN}. Candidates thicker than 5 µm, or than 3× this model's total film thickness " +
            "(at least 300 nm), are ignored. " +
            "One such alternative → B; two or more → C. Not evaluated when the AI fit did not run on this data."),
        ("Thickness precision → B or C",
            "Thickness scan: the film's thickness is fixed at points across ±40 % (refined near the minimum) and every other " +
            $"parameter is refit at each point. The 90 % range is where the RMSE stays ≤ {RangeRmseLevel:0.00} × its minimum; ± = half its width.\n" +
            $"A: ± ≤ max({Pct(TightPct)} of d, {TightNm} nm). B: ± ≤ max({Pct(LoosePct)} of d, {LooseNm} nm). Wider, or open at the scan edge → C.\n" +
            $"Absorbing film (k(633) > {AbsorbingK633}): A ≤ max({Pct(AbsorbingTightPct)}, {AbsorbingTightNm} nm), B ≤ max({Pct(AbsorbingLoosePct)}, {AbsorbingLooseNm} nm)."),
        ("Index precision → B or C",
            "n at 633 nm of the refit models inside the thickness range; ± = half their spread (nonlinear: it follows the fit, " +
            $"not a linear error estimate). A: ± ≤ {TightN}. B: ± ≤ {LooseN}. Wider → C. Absorbing film: A ≤ {AbsorbingTightN}, B ≤ {AbsorbingLooseN}.\n" +
            "The index plot's shaded band is the pointwise 90 % confidence range of n and k from the posterior of the fit's " +
            $"parameters, p(θ) ∝ exp(−Δχ²/2σ²) with σ² = χ²/(N − M) as for the error bars, inside the bounds and with k ≥ −{NegativeKFail}. It is " +
            "sampled by adaptive Metropolis: a Markov chain from the fit with steps θ' = θ + ε·A·z (A·Aᵀ = the fit's covariance, " +
            "every fitted parameter incl. thickness; ε tuned to ~30 % acceptance; A then re-learned from the chain so it follows " +
            "curved valleys); 5th–95th percentile at each wavelength. Linear in the parameters, this is exactly the covariance " +
            "answer; with correlated dispersion parameters, sets that no longer fit are not accepted."),
        ("Error bars and correlation",
            "Error bar (90 %) = 1.65 · √(Cᵢᵢ · χ² / (N − M)), C = (JᵀJ)⁻¹ at the solution, N data points, M fitted parameters. " +
            $"ρᵢⱼ = Cᵢⱼ / √(CᵢᵢCⱼⱼ). A value ≥ {WellDeterminedRatio:0}× its error bar is well determined; under {DeterminedRatio:0}× the data " +
            $"cannot tell it from zero; |ρ| ≥ {DegenerateRho} is an exact trade-off. When thickness scans exist, correlation and raw " +
            "error bars do not lower the grade by themselves: they widen the thickness and index ranges, which are graded above. " +
            $"Without a scan (no fitted film thickness), a parameter under {DeterminedRatio:0}× its error bar, or an exact trade-off, → C; " +
            "a correlation that costs precision → B."),
        ("Other criteria",
            "Unsupported term → B: an optional term (roughness, grading, non-uniformity, backside, an oscillator, Cauchy C…) that the " +
            $"data does not support: under {DeterminedRatio:0}× its error bar and lowering the RMSE by less than {Pct(ProbeAddGate)} (removed " +
            $"and refit), or removable at a cost of at most {Pct(OccamRemoveGate)} RMSE.\n" +
            "Parameter at its limit → B: a fitted value stopped at a bound (a term switched off at zero does not count).\n" +
            "Band gap below the spectrum → B: a Tauc-Lorentz Eg fitted below the lowest measured photon energy, unless the free Eg " +
            $"fits ≥ {Pct(ProbeAddGate)} better than Eg fixed just outside the spectrum.\n" +
            "More than one thickness → B: the thickness scan finds two or more local minima, more than 2 % apart, within 10 % of the best RMSE.\n" +
            $"Thin transparent top film → C: k < {ThinFilmMaxK} everywhere and n·d < {ThinFilmOpticalNm:0} nm with its optical constants fitted.\n" +
            $"Depolarized data → C (fair or poor fits): mean measured depolarization ≥ {Pct(DepolarizedFraction)} with neither non-uniformity " +
            "nor backside reflection in the model.\n" +
            $"Absorption model → C: a Cauchy top film whose fitted Urbach tail reaches k > {LargeUrbachK} at the UV edge, or whose " +
            "added absorption halves the RMSE: a band-edge (Tauc-Lorentz) model is needed."),
        ("Multi-sample",
            "Each sample is evaluated within the multi-sample model: the shared parameters stay at the joint values and only " +
            "that sample's own parameters are refit, so its ranges are what the joint analysis determines. The overall grade " +
            $"uses the joint fit and judges each thickness on its error bar instead of a scan (A ≥ {WellDeterminedRatio:0}×, B ≥ {DeterminedRatio:0}×), " +
            "the index on the Monte Carlo range."),
        ("Score",
            "The 0–100 score only places the model within its grade's band (A 85–100, B 70–84, C 55–69, D 40–54, F below 40); " +
            "it never changes the grade."),
    };
}
