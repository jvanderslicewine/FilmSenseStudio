using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Data;

/// <summary>How the source and detector were set up for a Mueller matrix measurement.</summary>
public enum MuellerGeometry
{
    Reflection = 0,
    StraightThrough = 1,
}

/// <summary>One LED's isotropic sample, as the instrument reports a measurement: N, C, S normalized (N² + C² + S² = 1) and
/// the degree of polarization. NaN where it couldn't be solved.</summary>
public readonly record struct IsotropicNcs(double N, double C, double S, double Dop)
{
    public static readonly IsotropicNcs None = new(double.NaN, double.NaN, double.NaN, double.NaN);

    public bool IsValid => double.IsFinite(N) && double.IsFinite(C) && double.IsFinite(S) && double.IsFinite(Dop);
}

/// <summary>A sample model's Mueller matrix spectrum: at each of its wavelengths the full 4×4 matrix, normalized to M11. What
/// the measurement shows of it is <see cref="MuellerData.FoldedElement"/> (at an LED solved for 12 elements, the fourth column
/// folded into the first three, as the measurement's solve folds the sample's; at one solved for all 16, the model's own).</summary>
public interface IMuellerModel
{
    double[] Wavelengths { get; }

    /// <summary>Element (row, col), 0-based, of the full 4×4 matrix normalized to M11, at wavelength index <paramref name="k"/>.</summary>
    double Element(int k, int row, int col);
}

/// <summary>A model's Mueller matrix spectrum as an isotropic sample's (<see cref="MuellerData.IsotropicElement"/>), from
/// its generated N, C, S and depolarization (the first angle): what an isotropic fit to N, C, S says the matrix is.</summary>
public sealed class IsotropicMuellerModel : IMuellerModel
{
    private readonly double[] _n, _c, _s, _dop;

    private IsotropicMuellerModel(double[] wavelengths, double[] n, double[] c, double[] s, double[] dop)
    {
        Wavelengths = wavelengths;
        _n = n;
        _c = c;
        _s = s;
        _dop = dop;
    }

    public double[] Wavelengths { get; }

    /// <summary>Element (row, col), 0-based, normalized to M11, at wavelength index <paramref name="k"/>.</summary>
    public double Element(int k, int row, int col) => MuellerData.IsotropicElement(row, col, _n[k], _c[k], _s[k], _dop[k]);

    /// <summary>Null without generated data.</summary>
    public static IsotropicMuellerModel? From(EllipsometryData? generated)
    {
        if (generated is null) return null;
        int len = generated.Wavelengths.Length;
        if (len == 0 || generated.N.Count == 0 || generated.C.Count == 0 || generated.S.Count == 0) return null;
        double[] n = generated.N[0], c = generated.C[0], s = generated.S[0];
        if (n.Length != len || c.Length != len || s.Length != len) return null;
        var depol = generated.Depolarization.Count > 0 && generated.Depolarization[0]?.Length == len
            ? generated.Depolarization[0] : new double[len];
        return new IsotropicMuellerModel(generated.Wavelengths, n, c, s, depol.Select(v => 1 - v).ToArray());
    }
}

/// <summary>The layer model's Mueller matrix spectrum from its generated data (the first angle): the matrix itself where
/// the 4×4 model computed it (<see cref="EllipsometryData.ModelMueller"/>), else an isotropic sample's from the generated
/// N, C, S and depolarization (<see cref="IsotropicMuellerModel"/>).</summary>
public sealed class LayerMuellerModel : IMuellerModel
{
    private readonly double[][] _elements;

    private LayerMuellerModel(double[] wavelengths, double[][] elements)
    {
        Wavelengths = wavelengths;
        _elements = elements;
    }

    public double[] Wavelengths { get; }

    public double Element(int k, int row, int col) => _elements[k][4 * row + col];

    /// <summary>Null without generated data.</summary>
    public static IMuellerModel? From(EllipsometryData? generated)
    {
        if (generated?.ModelMueller is { Count: > 0 } perAngle && perAngle[0] is { Length: > 0 } elements
            && elements.Length == generated.Wavelengths.Length && elements.All(m => m is { Length: 16 }))
            return new LayerMuellerModel(generated.Wavelengths, elements);
        return IsotropicMuellerModel.From(generated);
    }
}

/// <summary>
/// A measured Mueller matrix spectrum. Per LED, either all 16 elements of the sample's 4×4 Mueller matrix, where the incident
/// states span all four Stokes components (a source waveplate rotator turns the polarizer's linear states elliptical: a
/// complete generator, firmware 9.15; a run's LED where they don't is left unsolved), or the first three columns with the
/// source polarizer alone (its linear states leave the fourth column unmeasured; its own small circular part folds a little
/// of it into the three, <see cref="FoldIn"/>). <see cref="MeasuredColumns"/> says which. The frame is the instrument's
/// reflection frame (x = p, y = s, right-handed along the beam) in both geometries: straight-through, air reads as the
/// identity; in reflection, an isotropic sample reads [[1, −N, 0, 0], [−N, 1, 0, 0], [0, 0, C, S], [0, 0, −S, C]].
/// </summary>
public sealed class MuellerData
{
    /// <summary>The rows, and the columns a linear source measures (the polarizer alone: 12 elements).</summary>
    public const int Rows = 4, Columns = 3;

    /// <summary>The columns a complete generator measures (16 elements).</summary>
    public const int AllColumns = 4;

    /// <summary>
    /// The largest condition number of an LED's incident states (the square root of the ratio of the largest to the smallest
    /// eigenvalue of Σ s·sᵀ over its positions, s = S0…S3) for which a source waveplate run (<see cref="FsMuellerRaw.PlateRun"/>)
    /// is solved for all 16 elements. Its 4 × 2 design is well inside it (the fs50 plate: at most 4.8; the poorest designs the
    /// design check considered, 61). A run of the polarizer alone is always solved for 12 elements, however its numbers come
    /// out (its circular part is the source's own, a fixed combination of its linear states: fs50's runs, over 3·10⁶).
    /// </summary>
    public const double MaxCompleteCondition = 100;

    /// <summary>A 16-element LED whose incident condition number is above this is pointed out (<see cref="PoorlyConditioned"/>):
    /// its positions left too little of the design (a complete plate run's is about 3 to 5), so the noise and calibration
    /// errors weigh several times more in its elements.</summary>
    public const double PoorCondition = 10;

    public MuellerGeometry Geometry { get; init; }
    public DateTime Time { get; init; }
    public string Instrument { get; init; } = "";
    public string Firmware { get; init; } = "";
    public double SecondsPerPosition { get; init; }
    public double Temperature { get; init; }

    /// <summary>The incident states included the instrument's MM calibration (firmware 9.13); <see cref="Calibration"/>
    /// says which one, or why there was none.</summary>
    public bool MmCalibrated { get; init; }
    public string Calibration { get; init; } = "";

    /// <summary>The angle of incidence (deg) the measurement is analyzed at: the one the instrument's measurement files report
    /// (its calibrated angle, with the angle detector's tilt correction on a unit that has the Y-only one). NaN when unknown.</summary>
    public double AngleOfIncidence { get; init; } = double.NaN;

    /// <summary>Per LED (parallel to <see cref="Wavelengths"/>), its spectral lineshape from the instrument's wavelength
    /// calibration; null entries (or a null array) where it isn't known.</summary>
    public LedLineshape?[]? LedLineshapes { get; init; }

    public double[] Wavelengths { get; init; } = Array.Empty<double>();

    /// <summary>Per LED, the matrix as measured (not normalized: M11 is the intensity in the instrument's calibrated units):
    /// 4×4 where all 16 elements were solved, else 4×3 (<see cref="MeasuredColumns"/>). NaN where it couldn't be solved.</summary>
    public double[][,] Matrix { get; init; } = Array.Empty<double[,]>();

    /// <summary>Per LED, the RMS misfit of the positions to the solved matrix, relative to M11 (NaN when there were no spare
    /// positions: 4·n − 12 or, for 16 elements, 4·n − 16 degrees of freedom over n positions).</summary>
    public double[] Residual { get; init; } = Array.Empty<double>();

    /// <summary>The run measured with the source waveplate (firmware 9.15): its incident states are the plate calibration's
    /// (<see cref="PlateCalibration"/>), times each acquisition's calibrated brightness.</summary>
    public bool PlateRun { get; init; }

    /// <summary>Which source waveplate calibration a plate run's incident states come from (the instrument's text).</summary>
    public string PlateCalibration { get; init; } = "";

    /// <summary>LED <paramref name="led"/>'s measured columns: 4 where all 16 elements were solved, 3 where its incident states
    /// were linear (or didn't span all four Stokes components) and the fourth column isn't measured.</summary>
    public int MeasuredColumns(int led) => led < Matrix.Length ? Matrix[led].GetLength(1) : Columns;

    /// <summary>LED <paramref name="led"/>'s element (row, col) was measured (columns 1–3 always; column 4 where it was solved
    /// for 16 elements).</summary>
    public bool IsMeasured(int led, int col) => col < MeasuredColumns(led);

    /// <summary>Some LED was solved for all 16 elements: the fourth column is measured there.</summary>
    public bool HasColumn4 => _hasColumn4 ??= Enumerable.Range(0, Matrix.Length).Any(m => MeasuredColumns(m) == AllColumns);
    private bool? _hasColumn4;

    /// <summary>Per LED, the polarizer positions used (ones that couldn't be used, see <see cref="FsMuellerPosition.Overload"/>, or
    /// missing are left out).</summary>
    public int[] PositionsUsed { get; init; } = Array.Empty<int>();

    /// <summary>Per LED, the isotropic sample from the same data (<see cref="SolveIsotropic"/>, the ±45° positions as High accuracy measures it): the N, C, S
    /// an isotropic model is fit to. Empty when there were no per-position data.</summary>
    public IsotropicNcs[] Isotropic { get; init; } = Array.Empty<IsotropicNcs>();

    /// <summary>The instrument's per-position Stokes data the matrix was solved from (written to the file and read back).</summary>
    public FsMuellerRaw? Raw { get; init; }

    /// <summary>
    /// Per LED, the fold-in coefficients c = (c1, c2, c3): how the 12-element solve, which uses only the incident S0–S2, folds
    /// the sample's fourth column into the three it returns. The incident states have a small circular part S3 (the source
    /// polarizer's own), so for a sample with the full 4×4 matrix M the solve returns M[:, 0..2] + M[:, 3]·c, with
    /// c = (Σ_j S3_j·s_jᵀ)·(Σ_j s_j·s_jᵀ)⁻¹ over the positions it used (s_j = the incident S0–S2). Air (M = I) then reads
    /// m41 = c1, m42 = c2, m43 = c3. (0, 0, 0) at an LED solved for all 16 elements (nothing folds in: the fourth column is
    /// measured). NaN where the LED couldn't be solved; empty without per-position data (<see cref="Raw"/>).
    /// </summary>
    public double[][] FoldIn { get; init; } = Array.Empty<double[]>();

    /// <summary>Element (row, col), 0-based, normalized to M11 (so m11 = 1). The matrix is reported normalized: an
    /// absolute M11 would need the source intensity known as well as the polarization.</summary>
    public double Element(int led, int row, int col)
    {
        var m = Matrix[led];
        return m[row, col] / m[0, 0];
    }

    private static readonly double[] NoFoldIn = { 0, 0, 0 };

    /// <summary>LED <paramref name="led"/>'s fold-in coefficients (<see cref="FoldIn"/>); none (0, 0, 0) for data without
    /// the per-position data they come from.</summary>
    public double[] FoldInOf(int led) => led < FoldIn.Length ? FoldIn[led] : NoFoldIn;

    // The LEDs with a fold-in, in wavelength order (for FoldInAt).
    private int[]? _foldInLeds;

    /// <summary>The fold-in at <paramref name="wavelength"/>: an LED's own there, between two LEDs linear in wavelength, beyond
    /// the first or last LED that LED's. For drawing a model's smooth curve as the measurement shows it: the fold-in comes
    /// from each LED's incident states, so it is only known at the LEDs.</summary>
    public double[] FoldInAt(double wavelength)
    {
        _foldInLeds ??= Enumerable.Range(0, Math.Min(FoldIn.Length, Wavelengths.Length))
            .Where(m => double.IsFinite(FoldIn[m][0]) && double.IsFinite(FoldIn[m][1]) && double.IsFinite(FoldIn[m][2]))
            .OrderBy(m => Wavelengths[m]).ToArray();
        var leds = _foldInLeds;
        if (leds.Length == 0) return NoFoldIn;
        if (wavelength <= Wavelengths[leds[0]]) return FoldIn[leds[0]];
        for (int k = 1; k < leds.Length; k++)
        {
            double w0 = Wavelengths[leds[k - 1]], w1 = Wavelengths[leds[k]];
            if (wavelength > w1) continue;
            if (wavelength == w1) return FoldIn[leds[k]];   // exactly the LED's own
            double t = (wavelength - w0) / (w1 - w0);
            double[] a = FoldIn[leds[k - 1]], b = FoldIn[leds[k]];
            return new[] { a[0] + t * (b[0] - a[0]), a[1] + t * (b[1] - a[1]), a[2] + t * (b[2] - a[2]) };
        }
        return FoldIn[leds[^1]];
    }

    /// <summary>
    /// A model's element (row, col) as a measurement with fold-in <paramref name="c"/> shows it: for the first three columns
    /// (col &lt; 3), what the solve returns for a sample with the model's full matrix M, (M[row, col] + M[row, 3]·c[col]),
    /// normalized as the measurement is, by the solved M11 = M[0, 0] + M[0, 3]·c[0]; the fourth column is the model's own
    /// (measured at an LED solved for 16 elements, whose c is 0, so every element there is the model's own).
    /// </summary>
    public static double FoldedElement(IMuellerModel model, int k, int row, int col, double[] c)
    {
        if (col >= Columns) return model.Element(k, row, col);
        double m11 = model.Element(k, 0, 0) + model.Element(k, 0, 3) * c[0];
        return (model.Element(k, row, col) + model.Element(k, row, 3) * c[col]) / m11;
    }


    /// <summary>M11 as measured: the intensity, in the instrument's calibrated units (not part of the normalized matrix;
    /// it shows how much light there was).</summary>
    public double Intensity(int led) => Matrix[led][0, 0];

    public static string ElementName(int row, int col) => $"m{row + 1}{col + 1}";

    public static string GeometryText(MuellerGeometry g) => g == MuellerGeometry.StraightThrough ? "Straight-through" : "Reflection";

    /// <summary>The beam went straight through the sample (a transmission measurement), not off its surface.</summary>
    public bool IsStraightThrough => Geometry == MuellerGeometry.StraightThrough;

    /// <summary>Ties <paramref name="data"/>, this measurement's N, C, S read back from a project (which saves the
    /// measurement beside them, not in them), to the measurement again: each of their wavelengths to its LED. False,
    /// with nothing changed, when a wavelength is not one of this measurement's.</summary>
    public bool Relink(EllipsometryData data)
    {
        var leds = new int[data.Wavelengths.Length];
        for (int w = 0; w < leds.Length; w++)
        {
            double wavelength = data.Wavelengths[w];
            int led = Array.FindIndex(Wavelengths, x => Math.Abs(x - wavelength) < 1e-6);
            if (led < 0) return false;
            leds[w] = led;
        }
        data.Mueller = this;
        data.MuellerLeds = leds;
        return true;
    }

    /// <summary>The element is in one of the two 2×2 diagonal blocks (m11 m12 m21 m22; m33 m34 m43 m44), where an
    /// isotropic sample's N, C and S are. The off-diagonal blocks (m13 m14 m23 m24; m31 m32 m41 m42) are 0 for an
    /// isotropic sample: they show anisotropy.</summary>
    public static bool InDiagonalBlock(int row, int col) => (row < 2) == (col < 2);

    /// <summary>An isotropic sample's element (row, col), 0-based, normalized to M11: [[1, −N, 0, 0], [−N, 1, 0, 0],
    /// [0, 0, C, S], [0, 0, −S, C]] with N, C and S (normalized) times the degree of polarization. A depolarizing
    /// isotropic sample (an incoherent mix of isotropic ones) keeps this form, with m22 = m11.</summary>
    public static double IsotropicElement(int row, int col, double n, double c, double s, double dop) => (row, col) switch
    {
        (0, 0) or (1, 1) => 1,
        (0, 1) or (1, 0) => -n * dop,
        (2, 2) or (3, 3) => c * dop,
        (2, 3) => s * dop,
        (3, 2) => -s * dop,
        _ => 0,
    };

    /// <summary>
    /// The measurement as ellipsometric data for the Analysis window's fit: per LED, the isotropic sample's N, C, S,
    /// depolarization and Psi/Delta (<see cref="Isotropic"/>) with the LEDs' lineshapes, and the measurement itself
    /// (<see cref="EllipsometryData.Mueller"/>), which a model set to Mueller matrix modeling is fitted to element by
    /// element. In reflection at <see cref="AngleOfIncidence"/> (null when it isn't known); straight-through at 0°, the
    /// beam going through the sample along its normal (transmission: <see cref="IsStraightThrough"/>). LEDs that
    /// couldn't be solved are left out; null when none could.
    /// </summary>
    public EllipsometryData? ToEllipsometryData()
    {
        bool through = IsStraightThrough;
        if (!through && AngleOfIncidence is not (> 0 and < 90)) return null;
        var keep = Enumerable.Range(0, Math.Min(Wavelengths.Length, Isotropic.Length)).Where(m => Isotropic[m].IsValid).ToArray();
        if (keep.Length == 0) return null;
        var n = keep.Select(m => Isotropic[m].N).ToArray();
        var c = keep.Select(m => Isotropic[m].C).ToArray();
        var s = keep.Select(m => Isotropic[m].S).ToArray();
        Analysis.FsDataParser.DerivePsiDelta(n, c, s, out var psi, out var delta);
        var shapes = LedLineshapes is { } all && keep.All(m => m < all.Length && all[m] is not null)
            ? keep.Select(m => all[m]!).ToList() : null;
        double aoi = through ? 0.0 : AngleOfIncidence;
        return new EllipsometryData
        {
            ZoneAveraged = true,
            Mueller = this,
            MuellerLeds = keep,
            Wavelengths = keep.Select(m => Wavelengths[m]).ToArray(),
            AnglesOfIncidence = new List<double> { aoi },
            SelectedAngles = new List<double> { aoi },
            Psi = new List<double[]> { psi },
            Delta = new List<double[]> { delta },
            N = new List<double[]> { n },
            C = new List<double[]> { c },
            S = new List<double[]> { s },
            Depolarization = new List<double[]> { keep.Select(m => 1.0 - Isotropic[m].Dop).ToArray() },
            LedLineshapes = shapes,
            CollectedDate = Time == default ? null : Time,
        };
    }

    /// <summary>
    /// Solves each LED's matrix from the instrument's data: detected = M · incident at every position, by least squares over
    /// the positions that didn't overload. In a source waveplate run (<see cref="FsMuellerRaw.PlateRun"/>), where the LED's
    /// incident states span all four Stokes components (condition number at most <see cref="MaxCompleteCondition"/>), in
    /// S0–S3: all 16 elements, nothing folded in; an LED of the run where they don't (too few usable positions) is left
    /// unsolved (<see cref="TooFewPositions"/>): solved for 12 elements, the plate's large circular part would fold most of
    /// the fourth column into the three. A run of the polarizer alone, in the incident S0–S2 (its small circular part can't
    /// be told apart from the linear states, so it folds into the three columns, <see cref="FoldIn"/>): 12 elements.
    /// Also solves the isotropic sample (<see cref="SolveIsotropic"/>). <paramref name="angleOfIncidence"/> and
    /// <paramref name="lineshapes"/> (parallel to the raw wavelengths) are what the isotropic sample is analyzed with.
    /// </summary>
    public static MuellerData Solve(FsMuellerRaw raw, MuellerGeometry geometry, DateTime time, string instrument, string firmware,
        double angleOfIncidence = double.NaN, LedLineshape?[]? lineshapes = null)
    {
        int nLed = raw.Wavelengths.Length;
        var matrix = new double[nLed][,];
        var residual = new double[nLed];
        var used = new int[nLed];
        var foldIn = new double[nLed][];
        for (int m = 0; m < nLed; m++)
        {
            var rows = UsedRows(raw, m);
            if (CompleteInverse(raw, rows) is { } inv4)
            {
                // All 16 elements: M = (Σ x·sᵀ)·(Σ s·sᵀ)⁻¹ in S0–S3.
                used[m] = rows.Count;
                (matrix[m], residual[m]) = Solve16(rows, inv4);
                foldIn[m] = new double[3];
                continue;
            }
            var inv = raw.PlateRun ? null : NormalInverse(rows);   // a plate run's LED short of 16 elements: unsolved
            var b = new double[4, 3];
            foreach (var (s, x) in rows)
                for (int i = 0; i < 4; i++)
                    for (int j = 0; j < 3; j++) b[i, j] += x[i] * s[j];
            used[m] = rows.Count;
            foldIn[m] = FoldInFrom(rows, inv);
            var result = new double[4, 3];
            if (inv is null)
            {
                for (int i = 0; i < 4; i++)
                    for (int j = 0; j < 3; j++) result[i, j] = double.NaN;
                matrix[m] = result;
                residual[m] = double.NaN;
                continue;
            }
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 3; j++)
                    for (int k = 0; k < 3; k++) result[i, j] += b[i, k] * inv[k, j];
            matrix[m] = result;

            double sum = 0;
            foreach (var (s, x) in rows)
                for (int i = 0; i < 4; i++)
                {
                    double d = x[i] - (result[i, 0] * s[0] + result[i, 1] * s[1] + result[i, 2] * s[2]);
                    sum += d * d;
                }
            int dof = 4 * rows.Count - 12;
            residual[m] = dof > 0 && result[0, 0] != 0 ? Math.Sqrt(sum / dof) / Math.Abs(result[0, 0]) : double.NaN;
        }
        return new MuellerData
        {
            Geometry = geometry,
            Time = time,
            Instrument = instrument,
            Firmware = firmware,
            SecondsPerPosition = raw.SecondsPerPosition,
            Temperature = raw.Temperature,
            MmCalibrated = raw.MmCalibrated,
            Calibration = raw.Calibration,
            PlateRun = raw.PlateRun,
            PlateCalibration = raw.PlateCalibration,
            AngleOfIncidence = angleOfIncidence,
            LedLineshapes = lineshapes is { } ls && ls.Length == nLed ? (LedLineshape?[])ls.Clone() : null,
            Wavelengths = (double[])raw.Wavelengths.Clone(),
            Matrix = matrix,
            Residual = residual,
            PositionsUsed = used,
            FoldIn = foldIn,
            Isotropic = SolveIsotropic(raw),
            Raw = raw,
        };
    }

    /// <summary>Each LED's fold-in coefficients (<see cref="FoldIn"/>) from the instrument's data, over exactly the
    /// positions <see cref="Solve"/> uses (0 where it solves all 16 elements, NaN where it leaves a plate run's LED unsolved):
    /// for a file read back, whose matrix is read from its table.</summary>
    public static double[][] SolveFoldIn(FsMuellerRaw raw) =>
        Enumerable.Range(0, raw.Wavelengths.Length).Select(m =>
        {
            var rows = UsedRows(raw, m);
            return CompleteInverse(raw, rows) is not null ? new double[3] : FoldInFrom(rows, raw.PlateRun ? null : NormalInverse(rows));
        }).ToArray();

    /// <summary>LED <paramref name="led"/> would be solved for all 16 elements by <see cref="Solve"/> (a source waveplate run whose
    /// incident states there span all four Stokes components, condition number at most <see cref="MaxCompleteCondition"/>).</summary>
    public static bool SolvesComplete(FsMuellerRaw raw, int led) => CompleteInverse(raw, UsedRows(raw, led)) is not null;

    /// <summary>The LEDs solved for 16 elements from poorly conditioned incident states (condition number above
    /// <see cref="PoorCondition"/>: positions that couldn't be used took too much of the design away), with that condition
    /// number. Their elements are less certain than a complete run's. Empty without the per-position data (<see cref="Raw"/>).</summary>
    public IReadOnlyList<(int Led, double Condition)> PoorlyConditioned()
    {
        if (Raw is not { } raw) return Array.Empty<(int, double)>();
        var list = new List<(int Led, double Condition)>();
        for (int m = 0; m < Matrix.Length; m++)
        {
            if (!IsMeasured(m, AllColumns - 1) || !double.IsFinite(Matrix[m][0, 0])) continue;
            double c = IncidentCondition(raw, m);
            if (c > PoorCondition) list.Add((m, c));
        }
        return list;
    }

    /// <summary>A note on <see cref="PoorlyConditioned"/> ("16 elements from poorly conditioned positions at 369 nm (condition
    /// number 82): …"); null when there are none.</summary>
    public string? PoorlyConditionedText()
    {
        var poor = PoorlyConditioned();
        if (poor.Count == 0) return null;
        var c = System.Globalization.CultureInfo.CurrentCulture;
        string leds = string.Join(", ", poor.Select(p => $"{(p.Led < Wavelengths.Length ? Wavelengths[p.Led] : 0).ToString("0", c)} nm " +
                                                         $"(condition number {p.Condition.ToString("0", c)})"));
        return $"16 elements from poorly conditioned positions at {leds}: the positions left out took too much of the design " +
               "away (a complete run's condition number is about 3 to 5), so those elements are less certain.";
    }

    /// <summary>A source waveplate run's LEDs left unsolved with usable positions: too few of them for all 16 elements (their
    /// incident states didn't span all four Stokes components, <see cref="Solve"/>). Empty for a run of the polarizer alone.</summary>
    public IReadOnlyList<int> TooFewPositions() => !PlateRun ? Array.Empty<int>()
        : Enumerable.Range(0, Math.Min(Matrix.Length, Math.Min(PositionsUsed.Length, Wavelengths.Length)))
            .Where(m => PositionsUsed[m] > 0 && double.IsFinite(Wavelengths[m]) && !double.IsFinite(Matrix[m][0, 0])).ToArray();

    /// <summary>The condition number of LED <paramref name="led"/>'s incident states over the positions <see cref="Solve"/> uses:
    /// √(λmax/λmin) of Σ s·sᵀ, s = S0…S3 (how much the 16-element solve amplifies the detector noise, relative to the best
    /// case 1). Infinite when they don't span four dimensions (fewer than four positions, or the polarizer alone).</summary>
    public static double IncidentCondition(FsMuellerRaw raw, int led)
    {
        var rows = UsedRows(raw, led);
        if (rows.Count < AllColumns) return double.PositiveInfinity;
        var e = Eigenvalues4(Normal4(rows));
        return e[3] > 0 && e[0] > 0 ? Math.Sqrt(e[3] / e[0]) : double.PositiveInfinity;
    }

    /// <summary>The 16-element solve's inverse for a source waveplate run (the overload below); null for a run of the
    /// polarizer alone, which is solved for 12 elements whatever its numbers.</summary>
    private static double[,]? CompleteInverse(FsMuellerRaw raw, List<(double[] S, double[] X)> rows) =>
        raw.PlateRun ? CompleteInverse(rows) : null;

    /// <summary>The inverse of the incident S0–S3's normal matrix Σ s·sᵀ when the states span all four Stokes components
    /// with a condition number at most <see cref="MaxCompleteCondition"/> (and there are at least four of them); null otherwise.</summary>
    private static double[,]? CompleteInverse(List<(double[] S, double[] X)> rows)
    {
        if (rows.Count < AllColumns) return null;
        var a = Normal4(rows);
        var e = Eigenvalues4(a);
        if (!(e[3] > 0) || !(e[0] >= e[3] / (MaxCompleteCondition * MaxCompleteCondition))) return null;   // false for NaN too
        return Invert4(a);
    }

    private static double[,] Normal4(List<(double[] S, double[] X)> rows)
    {
        var a = new double[4, 4];
        foreach (var (s, _) in rows)
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++) a[i, j] += s[i] * s[j];
        return a;
    }

    /// <summary>The 16-element least squares: M = (Σ x·sᵀ)·<paramref name="inv"/>, and its residual relative to M11 over
    /// 4·n − 16 degrees of freedom (NaN without spare positions).</summary>
    private static (double[,] M, double Residual) Solve16(List<(double[] S, double[] X)> rows, double[,] inv)
    {
        var b = new double[4, 4];
        foreach (var (s, x) in rows)
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++) b[i, j] += x[i] * s[j];
        var result = new double[4, 4];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                for (int k = 0; k < 4; k++) result[i, j] += b[i, k] * inv[k, j];
        double sum = 0;
        foreach (var (s, x) in rows)
            for (int i = 0; i < 4; i++)
            {
                double d = x[i] - (result[i, 0] * s[0] + result[i, 1] * s[1] + result[i, 2] * s[2] + result[i, 3] * s[3]);
                sum += d * d;
            }
        int dof = 4 * rows.Count - 16;
        double residual = dof > 0 && result[0, 0] != 0 ? Math.Sqrt(sum / dof) / Math.Abs(result[0, 0]) : double.NaN;
        return (result, residual);
    }

    /// <summary>LED <paramref name="m"/>'s positions the solve uses (incident, detected): every one that didn't overload and
    /// has finite values, the incident S3 included (the fold-in needs it, and the solve and the fold-in must use the same
    /// positions).</summary>
    private static List<(double[] S, double[] X)> UsedRows(FsMuellerRaw raw, int m)
    {
        var rows = new List<(double[] S, double[] X)>();
        foreach (var p in raw.Positions)
        {
            if (p.Overload || m >= p.Incident.Length || m >= p.Detected.Length) continue;
            double[] s = p.Incident[m], x = p.Detected[m];
            if (Finite(s, 4) && Finite(x, 4)) rows.Add((s, x));
        }
        return rows;
    }

    /// <summary>The inverse of the incident S0–S2's normal matrix Σ s·sᵀ; null with fewer than three positions, or when they
    /// don't span three independent directions.</summary>
    private static double[,]? NormalInverse(List<(double[] S, double[] X)> rows)
    {
        var a = new double[3, 3];
        foreach (var (s, _) in rows)
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++) a[i, j] += s[i] * s[j];
        return rows.Count >= 3 ? Invert3(a) : null;
    }

    /// <summary>c = (Σ S3·sᵀ)·(Σ s·sᵀ)⁻¹ (<see cref="FoldIn"/>); NaN without a solve.</summary>
    private static double[] FoldInFrom(List<(double[] S, double[] X)> rows, double[,]? inv)
    {
        if (inv is null) return new[] { double.NaN, double.NaN, double.NaN };
        var w = new double[3];
        foreach (var (s, _) in rows)
            for (int i = 0; i < 3; i++) w[i] += s[3] * s[i];
        var c = new double[3];
        for (int j = 0; j < 3; j++)
            for (int k = 0; k < 3; k++) c[j] += w[k] * inv[k, j];
        return c;
    }

    /// <summary>
    /// Each LED's isotropic sample from the instrument's data, as the instrument's High accuracy (Zone Average)
    /// measurement gets it: its own one-position N, C, S solve (FS-1.cpp calcNCS) at the +45° and the −45° polarizer
    /// position separately, then the two positions' normalized N, C, S and degrees of polarization averaged and N, C, S
    /// normalized again (SingMeas.cpp ZoneAveMeas). A source waveplate run has those polarizer positions at each of its plate
    /// orientations: every one of them is solved (its incident state, made elliptical by the plate, is the one the solve
    /// uses) and they are averaged the same way. A one-position solve doesn't depend on how bright the source was there,
    /// so the result is the same with or without the MM calibration's brightness in the incident states, and an error in
    /// that brightness can't turn into a false N (as a joint solve over all eight positions would let it). A position that
    /// couldn't be used (overloaded, too little light or too noisy) is left out, and the others are used alone; NaN when
    /// none can be solved.
    /// </summary>
    public static IsotropicNcs[] SolveIsotropic(FsMuellerRaw raw)
    {
        int nLed = raw.Wavelengths.Length;
        var zones = raw.Positions.Where(p => !p.Overload && Math.Abs(Math.Abs(p.AngleDeg) - 45) < 1).ToList();
        var result = new IsotropicNcs[nLed];
        for (int m = 0; m < nLed; m++)
        {
            double n = 0, c = 0, s = 0, dop = 0;
            int count = 0;
            foreach (var p in zones)
            {
                if (m >= p.Incident.Length || m >= p.Detected.Length) continue;
                var one = SolveOnePosition(p.Incident[m], p.Detected[m]);
                if (!one.IsValid) continue;
                n += one.N;
                c += one.C;
                s += one.S;
                dop += one.Dop;
                count++;
            }
            double norm = Math.Sqrt(n * n + c * c + s * s);
            result[m] = count > 0 && norm > 0 ? new IsotropicNcs(n / norm, c / norm, s / norm, dop / count) : IsotropicNcs.None;
        }
        return result;
    }

    /// <summary>
    /// The instrument's isotropic solve at one polarizer position (FS-1.cpp calcNCS), from the incident Stokes vector W and
    /// the detected X: P and N from X0 = P·W0 − N·W1 and X1 = −N·W0 + P·W1, C and S from X2 = C·W2 + S·W3 and
    /// X3 = −S·W2 + C·W3; then DOP = √(N² + C² + S²) / P and N, C, S normalized.
    /// </summary>
    public static IsotropicNcs SolveOnePosition(double[] w, double[] x)
    {
        if (!Finite(w, 4) || !Finite(x, 4)) return IsotropicNcs.None;
        double d01 = w[0] * w[0] - w[1] * w[1], d23 = w[2] * w[2] + w[3] * w[3], scale = w[0] * w[0];
        if (!(Math.Abs(d01) > 1e-6 * scale) || !(d23 > 1e-6 * scale)) return IsotropicNcs.None;   // e.g. a 0° or 90° polarizer
        double p = (x[0] * w[0] - x[1] * w[1]) / d01, n = (x[0] * w[1] - x[1] * w[0]) / d01;
        double c = (x[3] * w[3] + x[2] * w[2]) / d23, s = (x[2] * w[3] - x[3] * w[2]) / d23;
        double norm = Math.Sqrt(n * n + c * c + s * s);
        return p > 0 && norm > 0 ? new IsotropicNcs(n / norm, c / norm, s / norm, norm / p) : IsotropicNcs.None;
    }

    private static bool Finite(double[] v, int n)
    {
        if (v.Length < n) return false;
        for (int i = 0; i < n; i++) if (!double.IsFinite(v[i])) return false;
        return true;
    }

    /// <summary>The inverse of a symmetric 3×3 normal matrix, or null when the incident states don't span three
    /// independent directions.</summary>
    private static double[,]? Invert3(double[,] a)
    {
        double c00 = a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1];
        double c01 = a[1, 2] * a[2, 0] - a[1, 0] * a[2, 2];
        double c02 = a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0];
        double det = a[0, 0] * c00 + a[0, 1] * c01 + a[0, 2] * c02;
        double scale = Math.Abs(a[0, 0]) + Math.Abs(a[1, 1]) + Math.Abs(a[2, 2]);
        if (!(Math.Abs(det) > 1e-9 * scale * scale * scale)) return null;
        var inv = new double[3, 3];
        inv[0, 0] = c00 / det;
        inv[0, 1] = (a[0, 2] * a[2, 1] - a[0, 1] * a[2, 2]) / det;
        inv[0, 2] = (a[0, 1] * a[1, 2] - a[0, 2] * a[1, 1]) / det;
        inv[1, 0] = c01 / det;
        inv[1, 1] = (a[0, 0] * a[2, 2] - a[0, 2] * a[2, 0]) / det;
        inv[1, 2] = (a[0, 2] * a[1, 0] - a[0, 0] * a[1, 2]) / det;
        inv[2, 0] = c02 / det;
        inv[2, 1] = (a[0, 1] * a[2, 0] - a[0, 0] * a[2, 1]) / det;
        inv[2, 2] = (a[0, 0] * a[1, 1] - a[0, 1] * a[1, 0]) / det;
        return inv;
    }

    /// <summary>The eigenvalues of a symmetric 4×4 matrix in increasing order (cyclic Jacobi rotations).</summary>
    private static double[] Eigenvalues4(double[,] a0)
    {
        var a = (double[,])a0.Clone();
        for (int sweep = 0; sweep < 50; sweep++)
        {
            double off = 0, diag = 0;
            for (int p = 0; p < 4; p++)
            {
                diag += a[p, p] * a[p, p];
                for (int q = p + 1; q < 4; q++) off += a[p, q] * a[p, q];
            }
            if (!(off > 1e-30 * diag)) break;   // NaN ends it too
            for (int p = 0; p < 3; p++)
                for (int q = p + 1; q < 4; q++)
                {
                    if (a[p, q] == 0) continue;
                    double theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                    double t = (theta >= 0 ? 1 : -1) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                    double c = 1 / Math.Sqrt(t * t + 1), s = t * c;
                    for (int k = 0; k < 4; k++)
                    {
                        double akp = a[k, p], akq = a[k, q];
                        a[k, p] = c * akp - s * akq;
                        a[k, q] = s * akp + c * akq;
                    }
                    for (int k = 0; k < 4; k++)
                    {
                        double apk = a[p, k], aqk = a[q, k];
                        a[p, k] = c * apk - s * aqk;
                        a[q, k] = s * apk + c * aqk;
                    }
                }
        }
        var e = new[] { a[0, 0], a[1, 1], a[2, 2], a[3, 3] };
        Array.Sort(e);
        return e;
    }

    /// <summary>The inverse of a 4×4 matrix (Gauss–Jordan with partial pivoting); null when singular.</summary>
    private static double[,]? Invert4(double[,] m)
    {
        var a = new double[4, 8];
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++) a[i, j] = m[i, j];
            a[i, 4 + i] = 1;
        }
        for (int col = 0; col < 4; col++)
        {
            int piv = col;
            for (int row = col + 1; row < 4; row++)
                if (Math.Abs(a[row, col]) > Math.Abs(a[piv, col])) piv = row;
            if (!(Math.Abs(a[piv, col]) > 0)) return null;
            if (piv != col)
                for (int j = 0; j < 8; j++) (a[col, j], a[piv, j]) = (a[piv, j], a[col, j]);
            double pv = a[col, col];
            for (int j = 0; j < 8; j++) a[col, j] /= pv;
            for (int row = 0; row < 4; row++)
            {
                if (row == col) continue;
                double f = a[row, col];
                if (f == 0) continue;
                for (int j = 0; j < 8; j++) a[row, j] -= f * a[col, j];
            }
        }
        var inv = new double[4, 4];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++) inv[i, j] = a[i, 4 + j];
        return inv;
    }
}
