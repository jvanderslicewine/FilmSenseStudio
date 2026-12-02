#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Production;

/// <summary>
/// The PRODUCTION CHECK: a system's calibration values compared with the OTHER systems in the production
/// history. Limits are plain mean ± k·σ (σ = the standard deviation of the reference systems, at least 3
/// needed), with the tolerances in <see cref="ProductionAlarms"/>: RMSEs one-sided (only a worse fit is
/// flagged), everything else two-sided. A flagged value turns red.
///
/// • LED lineshapes (<see cref="Check"/>): against the other systems' latest included FIXED-MIXING
///   spectrometer calibrations (E_L2 = E_R2 = one constant on every LED — the production method; fitted-mixing
///   calibrations are not comparable): all 7 lineshape parameters (P, W, E_L, E_R, E_L2, E_R2, S) and the fit
///   error. FS-8 and FS-4 keep SEPARATE histories; an FS-4 is seeded from the FS-8 units' LEDs at the same
///   wavelengths (within <see cref="SeedMatchNm"/>) until its own history has <see cref="OwnHistoryMinimum"/>
///   systems. Amplitude is never checked (capture brightness, not calibration).
/// • Final lineshapes (<see cref="CheckFinalLeds"/>): the lineshapes written after the wavelength-cal fit,
///   against the other systems' final lineshapes (same instrument type).
/// • Step values (<see cref="CheckStage"/>): every value a procedure step reported (straight-through,
///   System Calibration, …), against the same value in the other systems' latest usable step of that kind.
/// </summary>
public static class ProductionCheck
{
    // Per-LED field order (WvlCalData.txt lines and ProductionRecord.Leds).
    public const int FEn = 0, FAmp = 1, FBr = 2, FExpL = 3, FExpR = 4, FMixL = 5, FMixR = 6, FAsym = 7, FErr = 8;
    public const int FieldsPerLed = 9;

    /// <summary>One calibration: per LED, the 9 values in WvlCalData order.</summary>
    public sealed record CalRun(string Unit, double[][] Leds)
    {
        public int LedCount => Leds.Length;

        /// <summary>Mixing held fixed: E_L2 and E_R2 are one and the same value on every LED.</summary>
        public bool FixedMixing
        {
            get
            {
                if (Leds.Length == 0) return false;
                double m = Leds[0][FMixL];
                return Leds.All(l => Math.Abs(l[FMixL] - m) < 1e-9 && Math.Abs(l[FMixR] - m) < 1e-9);
            }
        }
    }

    /// <summary>Outside = beyond the production limit (red).</summary>
    public enum CheckState { Within, Outside, NotEnoughData, NotComparable }

    /// <summary>One checked LED value: the candidate, the reference mean and σ, the σ multiple applied (K), its
    /// limits (Lo is NaN for the one-sided fit error), and the reference count.</summary>
    public sealed record CheckCell(int Led, int Field, double Value, double Mean, double Sd, double K, double Lo, double Hi, int N, CheckState State);

    public sealed class CheckResult
    {
        public required string Unit { get; init; }
        public required List<CheckCell> Cells { get; init; }
        /// <summary>The reference units — the same for every value.</summary>
        public required List<string> RefUnits { get; init; }
        public required bool CandidateFixedMixing { get; init; }
        /// <summary>The candidate's instrument type ("FS-8"/"FS-4").</summary>
        public required string Instrument { get; init; }
        /// <summary>Which history the references came from, e.g. "FS-8" — or "FS-8 seed" for an FS-4 whose
        /// own history is not yet established.</summary>
        public required string RefSource { get; init; }
        /// <summary>Units in the candidate's OWN instrument history (excluding itself).</summary>
        public required int OwnHistoryUnits { get; init; }
        /// <summary>False for the final lineshapes, which are compared whatever their mixing terms.</summary>
        public bool RequiresFixedMixing { get; init; } = true;
        public bool IsSeed => RefSource.EndsWith("seed", StringComparison.Ordinal);
        public IEnumerable<CheckCell> Outside => Cells.Where(c => c.State == CheckState.Outside);
        /// <summary>Any value beyond the production limit — the send warning.</summary>
        public bool AnyOutside => Outside.Any();

        /// <summary>"LED2 E_L, LED4 P" — values beyond the limit, or empty.</summary>
        public string OutsideList => string.Join(", ", Outside.Select(c => $"LED{c.Led + 1} {FieldName(c.Field)}"));

        public string Summary =>
            RequiresFixedMixing && !CandidateFixedMixing ? "Not checked — the mixing terms are not held at one value on every LED " +
                                                           "(the mixing was fitted, or an LED fit failed)"
            : AnyOutside ? $"Beyond the production limits ({ProductionAlarms.ToleranceText}): {OutsideList}"
            : Cells.Any(c => c.State == CheckState.Within) ? $"All values within the production limits ({ProductionAlarms.ToleranceText})"
            : $"No production limit yet ({RefUnits.Count} reference unit(s); at least 3 needed)";
    }

    /// <summary>The checked values, in Results-table order: the 7 lineshape parameters, then fit error.</summary>
    public static readonly int[] CheckedFields = { FEn, FBr, FExpL, FExpR, FMixL, FMixR, FAsym, FErr };

    /// <summary>The final lineshapes' checked values: the 7 lineshape parameters (Amp and Err are the
    /// spectrometer's, carried over unchanged).</summary>
    public static readonly int[] FinalFields = { FEn, FBr, FExpL, FExpR, FMixL, FMixR, FAsym };

    public static string FieldName(int f) => f switch
    {
        FEn => "P", FBr => "W", FExpL => "E_L", FExpR => "E_R", FAsym => "S", FErr => "RMSE",
        FMixL => "E_L2", FMixR => "E_R2", FAmp => "Amp", _ => "?",
    };

    /// <summary>An FS-4's own history must have this many units before the FS-8 seed is dropped.</summary>
    public const int OwnHistoryMinimum = 3;

    /// <summary>Seed matching: an FS-8 LED stands in for an FS-4 LED within this many nm of its peak.</summary>
    public const double SeedMatchNm = 10.0;

    /// <summary>The σ multiple that applies to LED field <paramref name="field"/>.</summary>
    public static double SigmaFor(int field) => ProductionAlarms.SigmaFor(field == FErr);

    // ---- LED lineshapes ------------------------------------------------------------------------------

    /// <summary>The latest included fixed-mixing record of every system (other than
    /// <paramref name="excludeSystem"/>) in the <paramref name="instrument"/> history.</summary>
    private static List<CalRun> LatestRuns(string? excludeSystem, string instrument, IList<ProductionRecord> history,
        Dictionary<string, string> keys) =>
        history
            .Where(r => !r.Deleted && r.IncludeInReference && r.InstrumentType == instrument && r.Run.FixedMixing
                        && keys.TryGetValue(r.Id, out var k) && k != excludeSystem)
            .GroupBy(r => keys[r.Id])
            .Select(g => g.OrderByDescending(r => r.Date).ThenByDescending(r => r.Modified).First().Run)
            .OrderBy(r => r.Unit, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The production reference for <paramref name="candidate"/>: per reference system, that system's LED
    /// matching each candidate LED (null when it has none). Own instrument history normally; for an FS-4
    /// whose own history has fewer than <see cref="OwnHistoryMinimum"/> systems, the FS-8 systems' LEDs at
    /// the same wavelengths (the seed).
    /// </summary>
    private static (List<string> Units, List<double[]?[]> Aligned, string Source, int OwnUnits) References(
        string? excludeSystem, CalRun candidate, IList<ProductionRecord> list, Dictionary<string, string> keys)
    {
        string instrument = ProductionHistory.InstrumentFor(candidate.LedCount);
        var own = LatestRuns(excludeSystem, instrument, list, keys).Where(r => r.LedCount == candidate.LedCount).ToList();

        if (instrument == "FS-8" || own.Count >= OwnHistoryMinimum)
            return (own.Select(r => r.Unit).ToList(),
                    own.Select(r => r.Leds.Select(l => (double[]?)l).ToArray()).ToList(),
                    instrument, own.Count);

        // FS-4 seed: each FS-8 system's LED nearest each FS-4 LED's peak, if within SeedMatchNm.
        var fs8 = LatestRuns(excludeSystem, "FS-8", list, keys);
        var aligned = fs8.Select(r => candidate.Leds.Select(c =>
        {
            var match = r.Leds.OrderBy(l => Math.Abs(l[FEn] - c[FEn])).First();
            return Math.Abs(match[FEn] - c[FEn]) <= SeedMatchNm ? match : null;
        }).ToArray()).ToList();
        return (fs8.Select(r => r.Unit).ToList(), aligned, "FS-8 seed", own.Count);
    }

    /// <summary>Checks a new calibration <paramref name="candidate"/> of <paramref name="unit"/>, made at
    /// <paramref name="when"/>, against the other systems in <paramref name="history"/>. Its own system
    /// (that name calibrated within the previous 2 weeks) is left out; an older system of the same name is
    /// a different instrument and counts as a reference.</summary>
    public static CheckResult Check(string unit, CalRun candidate, IEnumerable<ProductionRecord> history, DateTime when)
    {
        var list = history as IList<ProductionRecord> ?? history.ToList();
        var keys = ProductionHistory.SystemKeys(list);
        return CheckAgainst(unit, ProductionHistory.SystemAt(unit, when, list, keys), candidate, list, keys);
    }

    /// <summary>Re-checks a kept record's spectrometer calibration against the other systems in
    /// <paramref name="history"/> (its own system left out).</summary>
    public static CheckResult CheckRecord(ProductionRecord rec, IEnumerable<ProductionRecord> history)
    {
        var list = history as IList<ProductionRecord> ?? history.ToList();
        var keys = ProductionHistory.SystemKeys(list);
        return CheckAgainst(rec.Unit, keys.GetValueOrDefault(rec.Id), rec.Run, list, keys);
    }

    private static CheckResult CheckAgainst(string unit, string? ownSystem, CalRun candidate,
        IList<ProductionRecord> list, Dictionary<string, string> keys)
    {
        var (refUnits, aligned, source, ownUnits) = References(ownSystem, candidate, list, keys);
        bool candFixed = candidate.FixedMixing;
        return new CheckResult
        {
            Unit = unit, Cells = LedCells(candidate, aligned, CheckedFields, candFixed), RefUnits = refUnits,
            CandidateFixedMixing = candFixed, Instrument = ProductionHistory.InstrumentFor(candidate.LedCount),
            RefSource = source, OwnHistoryUnits = ownUnits,
        };
    }

    /// <summary>The final lineshapes (after the wavelength-cal fit) of <paramref name="rec"/>, against the
    /// other systems' latest included final lineshapes of the same instrument type and LED count.
    /// Null when the record has none.</summary>
    public static CheckResult? CheckFinalLeds(ProductionRecord rec, IEnumerable<ProductionRecord> history)
    {
        if (rec.FinalLeds is not { Count: > 0 } final) return null;
        var list = history as IList<ProductionRecord> ?? history.ToList();
        var keys = ProductionHistory.SystemKeys(list);
        string? own = keys.GetValueOrDefault(rec.Id);
        var refs = list
            .Where(r => !r.Deleted && r.IncludeInReference && r.InstrumentType == rec.InstrumentType
                        && r.FinalLeds is { } f && f.Count == final.Count
                        && keys.TryGetValue(r.Id, out var k) && k != own)
            .GroupBy(r => keys[r.Id])
            .Select(g => g.OrderByDescending(r => r.Date).ThenByDescending(r => r.Modified).First())
            .ToList();
        var candidate = new CalRun(rec.Unit, final.ToArray());
        var aligned = refs.Select(r => r.FinalLeds!.Select(l => (double[]?)l).ToArray()).ToList();
        return new CheckResult
        {
            Unit = rec.Unit, Cells = LedCells(candidate, aligned, FinalFields, comparable: true),
            RefUnits = refs.Select(r => r.Unit).ToList(), CandidateFixedMixing = candidate.FixedMixing,
            Instrument = rec.InstrumentType, RefSource = rec.InstrumentType, OwnHistoryUnits = refs.Count,
            RequiresFixedMixing = false,
        };
    }

    private static List<CheckCell> LedCells(CalRun candidate, List<double[]?[]> aligned, int[] fields, bool comparable)
    {
        var cells = new List<CheckCell>();
        for (int j = 0; j < candidate.LedCount; j++)
        {
            foreach (int f in fields)
            {
                double x = candidate.Leds[j][f];
                if (!comparable)
                {
                    cells.Add(new CheckCell(j, f, x, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, 0, CheckState.NotComparable));
                    continue;
                }
                var refs = aligned.Where(a => j < a.Length && a[j] != null).Select(a => a[j]![f]).ToArray();
                var (mean, sd, k, lo, hi, n, state) = Limits(x, refs, f == FErr, SigmaFor(f));
                cells.Add(new CheckCell(j, f, x, mean, sd, k, lo, hi, n, state));
            }
        }
        return cells;
    }

    /// <summary>mean ± k·σ of <paramref name="refs"/> (sample SD) and where <paramref name="x"/> falls;
    /// one-sided (upper only) for an RMSE. Fewer than 3 references: NotEnoughData.</summary>
    private static (double Mean, double Sd, double K, double Lo, double Hi, int N, CheckState State) Limits(
        double x, double[] refs, bool upperOnly, double k)
    {
        const double nan = double.NaN;
        refs = refs.Where(double.IsFinite).ToArray();   // a stored NaN/Infinity would make every limit NaN (read as Within)
        int n = refs.Length;
        if (n < 3) return (nan, nan, nan, nan, nan, n, CheckState.NotEnoughData);

        double mean = refs.Average();
        double sd = Math.Sqrt(refs.Sum(r => (r - mean) * (r - mean)) / (n - 1));
        double hi = mean + k * sd;
        double lo = upperOnly ? nan : mean - k * sd;

        // A tiny tolerance: a HELD value (E_L2/E_R2 = 1.5 on every unit) has SD 0, so its limits collapse
        // onto it and must still accept the identical held value.
        double tol = 1e-9 * Math.Max(1.0, Math.Abs(mean));
        bool outside = !double.IsFinite(x) || x > hi + tol || (!double.IsNaN(lo) && x < lo - tol);
        return (mean, sd, k, lo, hi, n, outside ? CheckState.Outside : CheckState.Within);
    }

    // ---- step values ---------------------------------------------------------------------------------

    /// <summary>One checked step value (Lo is NaN for a one-sided RMSE).</summary>
    public sealed record ValueCheck(string Name, double Value, double Mean, double Sd, double K, double Lo, double Hi, int N, CheckState State);

    /// <summary>
    /// Every value of <paramref name="stage"/> (a step of <paramref name="rec"/>) against the same value in the
    /// other systems' latest usable step of the same kind (same instrument type, included records). Its own
    /// system is left out — for a record not yet in <paramref name="history"/>, the system its unit was
    /// calibrated as within the previous 2 weeks.
    /// </summary>
    public static List<ValueCheck> CheckStage(ProductionRecord rec, CalStage stage, IEnumerable<ProductionRecord> history)
    {
        var list = history as IList<ProductionRecord> ?? history.ToList();
        var keys = ProductionHistory.SystemKeys(list);
        string? own = keys.TryGetValue(rec.Id, out var k) ? k : ProductionHistory.SystemAt(rec.Unit, rec.Date, list, keys);

        // Per other system, its latest record that has a usable step of this kind.
        var refStages = list
            .Where(r => !r.Deleted && r.IncludeInReference && r.InstrumentType == rec.InstrumentType
                        && r.Stage(stage.Kind) is { Usable: true }
                        && keys.TryGetValue(r.Id, out var rk) && rk != own)
            .GroupBy(r => keys[r.Id])
            .Select(g => g.OrderByDescending(r => r.Date).ThenByDescending(r => r.Modified).First().Stage(stage.Kind)!)
            .ToList();

        var checks = new List<ValueCheck>();
        foreach (var (name, x) in stage.Values)
        {
            var refs = refStages.Where(s => s.Values.ContainsKey(name)).Select(s => s.Values[name]).ToArray();
            bool fitDiff = CalStageKind.IsFitDiff(name);
            var (mean, sd, kk, lo, hi, n, state) = Limits(x, refs, fitDiff, ProductionAlarms.SigmaFor(fitDiff));
            checks.Add(new ValueCheck(name, x, mean, sd, kk, lo, hi, n, state));
        }
        return checks;
    }

    /// <summary>"Straight-through RMSE" style list of the values outside the production limits.</summary>
    public static string OutsideList(IEnumerable<ValueCheck> checks) =>
        string.Join(", ", checks.Where(c => c.State == CheckState.Outside).Select(c => c.Name));
}
