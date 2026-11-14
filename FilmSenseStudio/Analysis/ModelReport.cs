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
    RemoveUnphysicalOscillator,   // ParamName: strength (Amp) of a needle oscillator: switch it off
    ConvertDrudeToIrPole,         // ParamName: Ep of a lossless Drude (Br at the floor): replace it with the IR pole (IRAmp = Ep²)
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
        or ReportActionKind.ConvertDrudeToIrPole;
}

/// <summary>One report finding. Severity: 0 = info, 1 = warning, 2 = severe. A null Action means
/// informational (no one-click fix).</summary>
public sealed record ModelFinding(ReportCategory Category, int Severity,
    string Title, string Detail, ReportAction? Action);

public sealed record CategoryResult(ReportCategory Category, int Score, string Summary);

/// <summary>Monte Carlo range of one film's optical constants: parameter sets drawn from the fit's covariance (error bars
/// with their correlations), n and k computed for each; the 5th-95th percentile band (90 %) per wavelength.</summary>
public sealed record NkBand(string Layer, double[] Wavelengths, double[] N, double[] NLo, double[] NHi,
    double[] K, double[] KLo, double[] KHi, double N633, double N633Lo, double N633Hi, int Draws);

/// <summary>Fit Diff against a film's thickness with every other parameter refit at each fixed thickness. The thickness
/// range is where the Fit Diff stays within 10 % of its minimum (RangeOpenLo/Hi: still inside at the scan's end).</summary>
public sealed record ThicknessScan(string Layer, double[] Thickness, double[] Mse, double BestThickness,
    double RangeLo, double RangeHi, bool RangeOpenLo = false, bool RangeOpenHi = false,
    double[] N633 = null, double[] K633 = null)
{
    /// <summary>Spread of n (or k) at 633 nm over the scan points inside the thickness range (Fit Diff within 10 % of
    /// its minimum): the index range the data allows, nonlinear. (NaN, NaN) without per-point n,k.</summary>
    public (double Lo, double Hi) RangeOf(double[] v)
    {
        if (v == null) return (double.NaN, double.NaN);
        double level = 1.10 * Mse.Min();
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
}

/// <summary>One model the AI fit tried: its class, final Fit Diff, Occam level and whether it was the pick.</summary>
public sealed record AiAlternative(string Model, double FitDiff, int Level, bool Picked,
    double Thickness = double.NaN, double N633 = double.NaN);

/// <summary>One sample of a multi-sample analysis, evaluated on its own.</summary>
public sealed record SampleReport(string Label, ModelReport Report);

/// <summary>One auto-correct attempt: the change, the Fit Diff and fit-parameter count before and after its refit, and
/// whether it was kept (a rejected change is rolled back).</summary>
/// <summary>The multi-sample parameter search: the parameters made per sample (besides thickness) and the joint Fit
/// Diff before and after.</summary>
public sealed record MsaSearchResult(IReadOnlyList<string> Added, double MseBefore, double MseAfter);

public sealed record CorrectionRound(int Round, string AppliedTitle, ReportAction Action,
    int ScoreBefore, int ScoreAfter, double MseAfter,
    double MseBefore = double.NaN, int ParamsBefore = 0, int ParamsAfter = 0, bool Kept = true);

/// <summary>
/// Result of the automated correction loop (report → apply a fix → re-fit → keep it only when the Fit Diff says so →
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

    /// <summary>Irreducible systematic floor on the ×1000 Fit Diff scale (1e-3 RMS in N/C/S):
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

    /// <summary>Combines per-(sample,angle,channel) sigmas into one floor on the ×1000 Fit Diff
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

    // Sparse path (no measured floor): absolute Fit Diff bands anchored in this codebase's own
    // conventions — the misfit-refine revert band treats ≈4 as acceptable (→ ≈78 here), the
    // extraction targets a "clean ~3" hand-fit model (→ ≈82), and 28-45 results are treated as
    // clearly deficient (→ ≤35). Sparse data cannot resolve small systematic misfit, so the
    // "fair" band is deliberately wide.
    private static readonly (double X, double S)[] SparseKnots =
        { (1.0, 100), (2.0, 90), (5.0, 75), (15.0, 50), (40.0, 25), (100.0, 0) };

    /// <summary>Piecewise-linear in ln(x) through the knots — continuous and strictly monotone
    /// decreasing, so ANY Fit Diff improvement raises the score.</summary>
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
    /// absolute Fit Diff scale (below 4, below 12 — the 75 and ~55 points of the sparse score curve).</summary>
    public static FitBand BandFor(double convergedMse, double effectiveFloorMse, bool dense)
    {
        double x = dense ? convergedMse / Math.Max(1e-9, effectiveFloorMse) : convergedMse;
        (double good, double fair) = dense ? (2.0, 6.0) : (4.0, 12.0);
        return x < good ? FitBand.Good : x < fair ? FitBand.Fair : FitBand.Poor;
    }

    // ---- auto-correct acceptance (on the refit Fit Diff, never on the score) ----

    /// <summary>An addition is kept when its refit clears the add gate (as the probes).</summary>
    public static bool AddAccepted(double beforeMse, double afterMse, bool severalParameters = false)
        => ProbePasses(beforeMse, afterMse, severalParameters);

    /// <summary>A removal is kept when the term cut the Fit Diff by less than the add gate: it would not have been
    /// added (1 − with/without &lt; 25 %, the AI ladder's "needed" test).</summary>
    public static bool RemovalAccepted(double beforeMse, double afterMse)
        => double.IsFinite(afterMse) && 1.0 - beforeMse / Math.Max(1e-12, afterMse) < ProbeAddGate;

    // ---- probe gates: the AI ladder's, on the Fit Diff itself ----------------

    /// <summary>Fit Diff cut an added one-parameter complexity must deliver (25 %, the AI ladder's add gate).</summary>
    public const double ProbeAddGate = 0.25;

    /// <summary>Fit Diff cut a several-parameter addition must deliver — an oscillator, a layer, a new dispersion model
    /// (50 %, the AI ladder's pair gate).</summary>
    public const double ProbeMultiGate = 0.50;

    /// <summary>Minimum absolute Fit Diff gain for an add-probe (guards near-zero baselines).</summary>
    public const double ProbeMinAbsGain = 0.02;

    /// <summary>Fit Diff a REMOVAL may cost and still brand the complexity unjustified (5 %, the AI ladder's). The
    /// 25 %-to-add vs 5 %-to-remove asymmetry is deliberate hysteresis: a complexity that just passed the add gate is
    /// never flagged for removal on the re-run.</summary>
    public const double OccamRemoveGate = 0.05;

    /// <summary>Fit Diff cut at which an add-probe finding becomes SEVERE.</summary>
    public const double ProbeSevereCut = 0.50;

    /// <summary>Add-probe pass test.</summary>
    public static bool ProbePasses(double baseMse, double probedMse, bool severalParameters = false)
        => probedMse <= baseMse * (1.0 - (severalParameters ? ProbeMultiGate : ProbeAddGate))
           && baseMse - probedMse >= ProbeMinAbsGain;

    /// <summary>True when the probe's Fit Diff cut reaches the severe band.</summary>
    public static bool ProbeSevere(double baseMse, double probedMse)
        => baseMse > 0 && 1.0 - probedMse / baseMse >= ProbeSevereCut;

    /// <summary>Occam test: removal is "free" (complexity unjustified) when it costs at most 5 % Fit Diff.</summary>
    public static bool RemovalIsFree(double baseMse, double removedMse)
        => removedMse <= baseMse * (1.0 + OccamRemoveGate);

    /// <summary>Sparse data (FS-4/FS-8) has no measured floor: at or below this Fit Diff (the sparse score's 90 point)
    /// the fit is within the instrument's accuracy, and an added oscillator or layer would fit noise.</summary>
    public const double SparseFloorMse = 2.0;

    /// <summary>At ≤1.5× the measured noise floor (dense) or ≤ <see cref="SparseFloorMse"/> (sparse) the fit already
    /// explains everything the data can resolve — added physics would fit noise.</summary>
    public static bool AtNoiseFloor(double convergedMse, double effectiveFloorMse, bool dense)
        => dense ? convergedMse <= 1.5 * effectiveFloorMse : convergedMse <= SparseFloorMse;
}
