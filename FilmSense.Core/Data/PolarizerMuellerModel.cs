#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Data;

/// <summary>
/// A polarizer as the sample model of a Mueller matrix measurement: a linear diattenuating retarder (a polarizer, ideal or
/// leaky, a waveplate, or both at once) with its axis at θ, one angle for every LED, and at each LED its diattenuation D and
/// retardance δ. Its matrix is M = R(−θ)·M0·R(θ), with
/// R(t) = [[1, 0, 0, 0], [0, cos2t, sin2t, 0], [0, −sin2t, cos2t, 0], [0, 0, 0, 1]] and
/// M0 = [[1, D, 0, 0], [D, 1, 0, 0], [0, 0, q·cosδ, q·sinδ], [0, 0, −q·sinδ, q·cosδ]], q = √(1 − D²),
/// normalized to M11 = 1. θ is in the source polarizer's convention (its incident states are g·(1, cos2θ_j, sin2θ_j, S3)):
/// an ideal polarizer (D = 1) at θ passes the source's state at θ_j = θ fully and blocks the one at θ + 90°. At θ = 0 it is
/// the isotropic sample's matrix with N = −D, C = q·cosδ, S = q·sinδ and no depolarization (<see cref="MuellerData.IsotropicElement"/>).
/// The model exists only at the LEDs it was fitted at (<see cref="PolarizerFit"/>).
/// </summary>
public sealed class PolarizerMuellerModel : IMuellerModel
{
    private readonly double[][,] _matrices;

    public PolarizerMuellerModel(double[] wavelengths, double thetaDeg, double[] d, double[] deltaDeg)
    {
        Wavelengths = wavelengths;
        ThetaDeg = thetaDeg;
        D = d;
        DeltaDeg = deltaDeg;
        _matrices = Enumerable.Range(0, wavelengths.Length).Select(k => Matrix(thetaDeg, d[k], deltaDeg[k])).ToArray();
    }

    /// <summary>The LEDs the model was fitted at.</summary>
    public double[] Wavelengths { get; }

    /// <summary>The axis (deg), in (−90, 90].</summary>
    public double ThetaDeg { get; }

    /// <summary>Per LED, the diattenuation (−1 … 1; positive: the axis at θ passes more).</summary>
    public double[] D { get; }

    /// <summary>Per LED, the retardance (deg), in (−180, 180].</summary>
    public double[] DeltaDeg { get; }

    public double Element(int k, int row, int col) => _matrices[k][row, col];

    /// <summary>The 4×4 matrix (normalized, M11 = 1) at axis <paramref name="thetaDeg"/>, diattenuation <paramref name="d"/>
    /// and retardance <paramref name="deltaDeg"/>.</summary>
    public static double[,] Matrix(double thetaDeg, double d, double deltaDeg)
    {
        double q = Math.Sqrt(Math.Max(0, 1 - d * d)), r = deltaDeg * Math.PI / 180;
        return Matrix(thetaDeg * Math.PI / 180, d, q * Math.Cos(r), q * Math.Sin(r));
    }

    /// <summary>R(−θ)·M0·R(θ) written out, with θ in radians and M0's retarding block given as (a, b) = q·(cosδ, sinδ).</summary>
    internal static double[,] Matrix(double theta, double d, double a, double b)
    {
        double c = Math.Cos(2 * theta), s = Math.Sin(2 * theta);
        return new[,]
        {
            { 1, d * c, d * s, 0 },
            { d * c, c * c + a * s * s, c * s * (1 - a), -b * s },
            { d * s, c * s * (1 - a), s * s + a * c * c, b * c },
            { 0, b * s, -b * c, a },
        };
    }
}

/// <summary>
/// The polarizer model (<see cref="PolarizerMuellerModel"/>) fitted to a Mueller matrix measurement: one axis θ for every
/// LED, a diattenuation and a retardance at each, by unweighted least squares of the measured elements per LED other than
/// m11 (normalized to M11) against the model's as the measurement's solve returns them: at an LED solved for 12 elements its
/// 11, with the model's fourth column folded in (<see cref="MuellerData.FoldedElement"/>); at one solved for all 16 (a source
/// waveplate run) its 15, the model's own, nothing folded in. Over every LED that was solved and whose fold-in is known.
/// <para>
/// Undetermined angles are reported as such, not as numbers. θ is the axis of the sample's anisotropy: with none (air, every
/// LED about the identity) it is undetermined, and so is δ at an LED where the sample is an ideal polarizer (|D| → 1: no
/// light is left to retard). θ counts as determined only where the sample is clearly not the identity, at some LED further
/// from it than <see cref="AxisNoiseMultiple"/> times that LED's noise (‖M0 − I‖ = √(2D² + 2(1 − q·cosδ)² + 2(q·sinδ)²)
/// against its solve's residual, <see cref="MuellerData.Residual"/>; where the solve had no spare positions, the LED's own
/// rms misfit), and where the vector that defines it is at least three standard errors long (2σθ ≤ 1/3 rad: σθ ≤ 9.5°). δ
/// likewise needs q above <see cref="NoiseMultiple"/> times the LED's noise and its own standard error, and σδ ≤ 1/3 rad
/// (19°); where q isn't, |D| is at its bound (<see cref="DAtBound"/>). The standard error alone isn't enough: fitted to
/// noise, the anisotropy comes out as large as the noise allows, and θ looks determined to a few degrees, at a different
/// angle every run. θ is held at its starting value while it can't be determined, so the fit can't wander along it.
/// </para>
/// <para>
/// The model's (D, θ, δ) and (−D, θ + 90°, −δ) are the same matrix. The one reported: D ≥ 0 at the LED with the largest |D|
/// that stands out of its noise (<see cref="ClearlyNonZero"/> standard errors); for a retarder with no such D (a waveplate,
/// where the sign of D is noise), δ in [0°, 180°] at the LED with the most retardance that stands out (the largest
/// q·|sinδ|); with neither (a half-wave plate or air, where θ and θ + 90° are the same matrix), θ in (−45°, 45°].
/// </para>
/// Standard errors are (JᵀJ)⁻¹·SSR/(n − p), except for D at its bound (<see cref="DAtBound"/>).
/// </summary>
public sealed class PolarizerFit
{
    /// <summary>The fitted model, at the LEDs that were fitted (θ at its starting value where undetermined).</summary>
    public PolarizerMuellerModel Model { get; private init; } = null!;

    /// <summary>The measurement's LED index for each of the model's wavelengths.</summary>
    public int[] Leds { get; private init; } = Array.Empty<int>();

    public double ThetaDeg => Model.ThetaDeg;

    /// <summary>θ's standard error (deg); NaN where undetermined.</summary>
    public double ThetaErrorDeg { get; private init; }

    public bool ThetaDetermined { get; private init; }

    /// <summary>Per LED (parallel to the model's wavelengths), the standard errors of D and δ (deg); δ's NaN where undetermined.
    /// At its bound (<see cref="DAtBound"/>) D's is from its own elements alone.</summary>
    public double[] DError { get; private init; } = Array.Empty<double>();
    public double[] DeltaErrorDeg { get; private init; } = Array.Empty<double>();
    public bool[] DeltaDetermined { get; private init; } = Array.Empty<bool>();

    /// <summary>
    /// Per LED, |D| is at its bound, 1: an ideal polarizer there to within the noise (the light left to retard, q, no more
    /// than <see cref="NoiseMultiple"/> times the LED's noise or its own standard error; δ is undetermined there). Through
    /// D = sin u its standard error would go to 0 whatever the data (dD/du = 0 at the bound), and the model's tie of D to the
    /// retarding block (D² + q² = 1: no depolarization) would set it: there D's standard error is the one it has as a
    /// parameter of its own with the rest held, from the elements it moves (m12, m13, m21, m31). The model has no
    /// depolarization, so a polarizer that lets a little unpolarized light through reads |D| = 1 there too (its rms misfit
    /// shows the leak).
    /// </summary>
    public bool[] DAtBound { get; private init; } = Array.Empty<bool>();

    /// <summary>Per LED, the rms misfit of its 11 elements (15 where all 16 were measured); and over every element fitted.</summary>
    public double[] Rms { get; private init; } = Array.Empty<double>();
    public double OverallRms { get; private init; }

    /// <summary>The elements fitted (n), the parameters fitted (p) and the Levenberg–Marquardt iterations it took.</summary>
    public int Points { get; private init; }
    public int Parameters { get; private init; }
    public int Iterations { get; private init; }

    /// <summary>The model was compared with the measurement with its fourth column folded in (false: as if the source had no
    /// circular part, for comparison).</summary>
    public bool UsesFoldIn { get; private init; }

    /// <summary>The largest standard error (rad) of an angle's double (2θ) or of δ that still counts as determined: the
    /// vector defining the angle at least three standard errors long.</summary>
    public const double UndeterminedAngle = 1.0 / 3;

    /// <summary>How many times an LED's noise (its solve's residual), and its own standard error, the light left to retard
    /// must exceed for δ to count as determined there (at or below either, |D| is at its bound, <see cref="DAtBound"/>).</summary>
    public const double NoiseMultiple = 3;

    /// <summary>How many standard errors from 0 a D or a retardance must be for its sign to choose between the two equivalent
    /// answers. Every LED is tried: at three, noise alone would pass at one of eight LEDs in about one run in fifty, and turn
    /// a waveplate's reported axis by 90°.</summary>
    public const double ClearlyNonZero = 5;

    /// <summary>How many times an LED's noise the sample's distance from the identity must exceed, at one LED at least, for
    /// θ to count as determined. Higher than <see cref="NoiseMultiple"/>: every LED is tried, and each LED's noise is itself an
    /// estimate, so noise alone would now and then pass a lower one at some LED.</summary>
    public const double AxisNoiseMultiple = 5;

    /// <summary>Below this a D or a retardance is 0 whatever its standard error (noise-free data, whose standard errors are
    /// rounding).</summary>
    private const double Resolution = 1e-9;

    /// <summary>Fits the model to <paramref name="data"/>; null with no solved LED. <paramref name="foldIn"/> false compares the
    /// model's elements without the fourth column's fold-in (to see what the fold-in does).</summary>
    public static PolarizerFit? Fit(MuellerData data, bool foldIn = true)
    {
        // Every solved LED; with the fold-in, those whose fold-in is known (a file without an LED's per-position data has its
        // matrix, but the model can't be compared with it as the solve returns it).
        var leds = Enumerable.Range(0, data.Wavelengths.Length)
            .Where(m => m < data.Matrix.Length && double.IsFinite(data.Element(m, 0, 0)) && (!foldIn || data.FoldInOf(m).All(double.IsFinite)))
            .ToArray();
        int nl = leds.Length;
        if (nl == 0) return null;
        var y = new double[nl][,];
        var c = new double[nl][];
        var points = new List<(int K, int Row, int Col)>();
        for (int k = 0; k < nl; k++)
        {
            // The LED's measured columns: 3, or 4 where all 16 elements were solved (its fold-in is 0 there).
            int cols = data.MeasuredColumns(leds[k]);
            y[k] = new double[4, cols];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < cols; j++)
                {
                    y[k][i, j] = data.Element(leds[k], i, j);
                    if (i + j > 0 && double.IsFinite(y[k][i, j])) points.Add((k, i, j));
                }
            c[k] = foldIn && cols == MuellerData.Columns ? data.FoldInOf(leds[k]) : new double[3];
        }
        var problem = new Problem(y, c, points);
        int np = 1 + 2 * nl;

        // Starting values at an axis θ0: each LED's matrix turned to it, R(θ0)·m·R(−θ0), gives D from its m12, and q and δ from
        // its retarding block (m33 = q·cosδ, m43 = −q·sinδ).
        double[] Start(double theta0)
        {
            var start = new double[np];
            start[0] = theta0;
            for (int k = 0; k < nl; k++)
            {
                var t = Turned(y[k], theta0);
                double d0 = double.IsFinite(t[0, 1]) ? t[0, 1] : 0, a0 = t[2, 2], b0 = -t[3, 2];
                if (!double.IsFinite(a0) || !double.IsFinite(b0)) { a0 = Math.Sqrt(Math.Max(0, 1 - d0 * d0)); b0 = 0; }
                start[1 + 2 * k] = Math.Atan2(d0, Math.Sqrt(a0 * a0 + b0 * b0));
                start[2 + 2 * k] = Math.Atan2(b0, a0);
            }
            return start;
        }
        // θ0: the first row is the diattenuation alone (m12 = D·cos2θ, m13 = D·sin2θ, untouched by the fold-in), so the LED
        // where it is largest gives the axis of a polarizer; a waveplate has none, so a 1° scan too, keeping the axis whose
        // starting values fit best.
        int strongest = Enumerable.Range(0, nl).Select(k => (k, d: Math.Sqrt(y[k][0, 1] * y[k][0, 1] + y[k][0, 2] * y[k][0, 2])))
            .Where(t => double.IsFinite(t.d)).OrderByDescending(t => t.d).Select(t => t.k).DefaultIfEmpty(0).First();
        double fromRow = 0.5 * Math.Atan2(y[strongest][0, 2], y[strongest][0, 1]);
        var p = Start(double.IsFinite(fromRow) ? fromRow : 0);
        double startCost = problem.Cost(p);
        for (int deg = -90; deg < 90; deg++)
        {
            var trial = Start(deg * Math.PI / 180);
            double cost = problem.Cost(trial);
            if (cost < startCost) { startCost = cost; p = trial; }
        }

        // Each LED's noise: its solve's residual (relative to M11); where the solve had no spare positions (three usable, so it
        // is exact and its residual NaN), the LED's own rms misfit at the parameters tested. θ is determined where some LED is
        // clearly not the identity and its standard error allows.
        var residual = leds.Select(m => m < data.Residual.Length ? data.Residual[m] : double.NaN).ToArray();
        double[] Noise(double[] q)
        {
            if (residual.All(double.IsFinite)) return residual;
            var rms = problem.LedRms(q);
            return Enumerable.Range(0, nl).Select(k => double.IsFinite(residual[k]) ? residual[k] : rms[k]).ToArray();
        }
        var perLed = Enumerable.Range(1, np - 1).ToArray();
        var all = Enumerable.Range(0, np).ToArray();
        bool AxisDetermined(double[] q)
        {
            var noise = Noise(q);
            return Enumerable.Range(0, nl).Any(k => FromIdentity(q, k) > AxisNoiseMultiple * noise[k]) && problem.Determines(q, all, 0);
        }

        // 1. θ held at its starting value; 2. θ freed only when the data determine it.
        int iterations = problem.Minimize(p, perLed);
        bool thetaFree = AxisDetermined(p);
        if (thetaFree)
        {
            var p2 = (double[])p.Clone();
            iterations += problem.Minimize(p2, all);
            if (AxisDetermined(p2)) p = p2;
            else thetaFree = false;   // a borderline case: back to the held axis
        }
        var free = thetaFree ? all : perLed;
        var variance = problem.Variances(p, free);
        double Var(int index) => Array.IndexOf(free, index) is int at and >= 0 ? variance[at] : double.NaN;
        var finalNoise = Noise(p);
        double s2 = points.Count > free.Length ? problem.Cost(p) / (points.Count - free.Length) : double.NaN;

        // Reported as D = sin u (q = cos u; a negative q is δ + 180°); θ in (−90°, 90°], δ in (−180°, 180°].
        var dd = new double[nl];
        var dErr = new double[nl];
        var atBound = new bool[nl];
        var delta = new double[nl];
        var deltaErr = new double[nl];
        var deltaOk = new bool[nl];
        for (int k = 0; k < nl; k++)
        {
            double u = p[1 + 2 * k], q = Math.Cos(u);
            dd[k] = Math.Sin(u);
            delta[k] = p[2 + 2 * k] + (q < 0 ? Math.PI : 0);
            // Light left to retard, standing out of the LED's noise and of its own standard error (σq = |D|·σu, which the misfit
            // inflates: a leaky polarizer's): δ can be determined. Otherwise |D| is at its bound, 1, where its standard error
            // through D = sin u would be 0 whatever the data: there it is D's own (DAtBound).
            double su = Math.Sqrt(Var(1 + 2 * k));
            bool light = Math.Abs(q) > NoiseMultiple * finalNoise[k] && Math.Abs(q) > NoiseMultiple * Math.Abs(dd[k]) * su;   // false for NaN too
            atBound[k] = !light;
            dErr[k] = light ? Math.Abs(q) * su : Math.Sqrt(problem.OwnDVariance(p, k, s2));
            double sd = Math.Sqrt(Var(2 + 2 * k));
            deltaOk[k] = light && sd <= UndeterminedAngle;   // false for NaN / infinite too
            deltaErr[k] = deltaOk[k] ? sd * 180 / Math.PI : double.NaN;
        }

        // (D, θ, δ) and (−D, θ + 90°, −δ) are the same matrix. D ≥ 0 at the LED with the largest |D| that stands out of its
        // noise; for a retarder without one (a waveplate: there the sign of D is noise, and keying on it would turn the axis
        // by 90° from one run to the next), δ in [0°, 180°] at the LED with the most retardance that stands out, b = q·sinδ;
        // with neither (a half-wave plate, or air: θ and θ + 90° are the same matrix), θ in (−45°, 45°].
        double theta = p[0];
        bool flip;
        int byD = Strongest(dd, dErr);
        if (byD >= 0) flip = dd[byD] < 0;
        else
        {
            var b = new double[nl];
            var bErr = new double[nl];
            for (int k = 0; k < nl; k++)
            {
                double q = Math.Sqrt(Math.Max(0, 1 - dd[k] * dd[k])), sin = Math.Sin(delta[k]), cos = Math.Cos(delta[k]);
                b[k] = q * sin;
                bErr[k] = Math.Sqrt(dd[k] * sin * dd[k] * sin * Var(1 + 2 * k) + q * cos * q * cos * Var(2 + 2 * k));
            }
            int byB = Strongest(b, bErr);
            double axis = Wrap(theta, Math.PI);
            flip = byB >= 0 ? b[byB] < 0 : !(axis > -Math.PI / 4 && axis <= Math.PI / 4);
        }
        if (flip)
        {
            theta += Math.PI / 2;
            for (int k = 0; k < nl; k++) { dd[k] = -dd[k]; delta[k] = -delta[k]; }
        }
        double thetaDeg = Wrap(theta * 180 / Math.PI, 180);
        for (int k = 0; k < nl; k++) delta[k] = Wrap(delta[k] * 180 / Math.PI, 360);

        var r = problem.Residuals(p);
        var rms = problem.LedRms(p);

        return new PolarizerFit
        {
            Model = new PolarizerMuellerModel(leds.Select(m => data.Wavelengths[m]).ToArray(), thetaDeg, dd, delta),
            Leds = leds,
            ThetaErrorDeg = thetaFree ? Math.Sqrt(Var(0)) * 180 / Math.PI : double.NaN,
            ThetaDetermined = thetaFree,
            DError = dErr,
            DAtBound = atBound,
            DeltaErrorDeg = deltaErr,
            DeltaDetermined = deltaOk,
            Rms = rms,
            OverallRms = Math.Sqrt(r.Sum(v => v * v) / r.Length),
            Points = r.Length,
            Parameters = free.Length,
            Iterations = iterations,
            UsesFoldIn = foldIn,
        };
    }

    /// <summary>LED <paramref name="k"/>'s fitted matrix's distance from the identity, ‖M0 − I‖ (the same at any axis): what
    /// makes the axis matter.</summary>
    private static double FromIdentity(double[] p, int k)
    {
        double u = p[1 + 2 * k], dl = p[2 + 2 * k], d = Math.Sin(u), q = Math.Cos(u);
        double a = q * Math.Cos(dl), b = q * Math.Sin(dl);
        return Math.Sqrt(2 * (d * d + (1 - a) * (1 - a) + b * b));
    }

    /// <summary>Of the LEDs whose value stands out of its noise (more than <see cref="ClearlyNonZero"/> standard errors from 0,
    /// and more than <see cref="Resolution"/>), the one with the largest |value|; −1 for none.</summary>
    private static int Strongest(double[] value, double[] error)
    {
        int best = -1;
        for (int k = 0; k < value.Length; k++)
            if (Math.Abs(value[k]) > Resolution && Math.Abs(value[k]) > ClearlyNonZero * error[k]   // false for a NaN error
                && (best < 0 || Math.Abs(value[k]) > Math.Abs(value[best])))
                best = k;
        return best;
    }

    /// <summary><paramref name="value"/> wrapped into (−period/2, period/2].</summary>
    private static double Wrap(double value, double period)
    {
        double w = value - period * Math.Floor(value / period + 0.5);   // [−period/2, period/2)
        return w <= -period / 2 ? w + period : w;
    }

    /// <summary>The measured matrix's first three columns turned to an axis at <paramref name="theta"/> (rad): R(θ)·m·R(−θ)
    /// (R(−θ)'s first three columns: the starting values need only those, and every measurement has them).</summary>
    private static double[,] Turned(double[,] m, double theta)
    {
        double c = Math.Cos(2 * theta), s = Math.Sin(2 * theta);
        var cols = new double[4, 3];
        for (int i = 0; i < 4; i++)
        {
            cols[i, 0] = m[i, 0];
            cols[i, 1] = c * m[i, 1] + s * m[i, 2];
            cols[i, 2] = -s * m[i, 1] + c * m[i, 2];
        }
        var t = new double[4, 3];
        for (int j = 0; j < 3; j++)
        {
            t[0, j] = cols[0, j];
            t[1, j] = c * cols[1, j] + s * cols[2, j];
            t[2, j] = -s * cols[1, j] + c * cols[2, j];
            t[3, j] = cols[3, j];
        }
        return t;
    }

    /// <summary>The least-squares problem: parameters p = (θ, u1, δ1, u2, δ2, …) in radians with D = sin u and the retarding
    /// block (a, b) = cos u·(cosδ, sinδ), residuals measured − model (folded) at the fitted elements.</summary>
    private sealed class Problem
    {
        private readonly double[][,] _y;
        private readonly double[][] _c;
        private readonly List<(int K, int Row, int Col)> _points;

        public Problem(double[][,] y, double[][] c, List<(int K, int Row, int Col)> points)
        {
            _y = y;
            _c = c;
            _points = points;
        }

        public double Cost(double[] p)
        {
            var r = Residuals(p);
            return Dot(r, r);
        }

        /// <summary>Each LED's rms misfit at <paramref name="p"/> (NaN for one with no element fitted).</summary>
        public double[] LedRms(double[] p)
        {
            var r = Residuals(p);
            var sum = new double[_y.Length];
            var count = new int[_y.Length];
            for (int n = 0; n < r.Length; n++)
            {
                sum[_points[n].K] += r[n] * r[n];
                count[_points[n].K]++;
            }
            return Enumerable.Range(0, _y.Length).Select(k => count[k] > 0 ? Math.Sqrt(sum[k] / count[k]) : double.NaN).ToArray();
        }

        /// <summary>The variance LED <paramref name="k"/>'s D has as a parameter of its own with the rest held (the axis and
        /// the retarding block): from the elements it moves, m12 = D·cos2θ, m13 = D·sin2θ, m21 and m31 (the fourth column
        /// doesn't depend on D, so nothing folds in), at the residual variance <paramref name="s2"/>.</summary>
        public double OwnDVariance(double[] p, int k, double s2)
        {
            double c = Math.Cos(2 * p[0]), s = Math.Sin(2 * p[0]), sum = 0;
            foreach (var (led, i, j) in _points)
            {
                if (led != k) continue;
                double dm = (i, j) switch { (0, 1) or (1, 0) => c, (0, 2) or (2, 0) => s, _ => 0 };
                sum += dm * dm;
            }
            return sum > 0 ? s2 / sum : double.PositiveInfinity;
        }

        public double[] Residuals(double[] p)
        {
            var folded = new double[_y.Length][,];
            for (int k = 0; k < _y.Length; k++)
            {
                double u = p[1 + 2 * k], dl = p[2 + 2 * k], q = Math.Cos(u);
                folded[k] = Folded(PolarizerMuellerModel.Matrix(p[0], Math.Sin(u), q * Math.Cos(dl), q * Math.Sin(dl)), _c[k]);
            }
            var r = new double[_points.Count];
            for (int n = 0; n < r.Length; n++)
            {
                var (k, i, j) = _points[n];
                r[n] = _y[k][i, j] - folded[k][i, j];
            }
            return r;
        }

        /// <summary>The residuals' derivatives (n × free) with respect to the parameters in <paramref name="free"/>.</summary>
        public double[,] Jacobian(double[] p, int[] free)
        {
            int nl = _y.Length;
            // Per LED: d(folded)/dθ, d/du, d/dδ.
            var dTheta = new double[nl][,];
            var dU = new double[nl][,];
            var dDelta = new double[nl][,];
            double cth = Math.Cos(2 * p[0]), sth = Math.Sin(2 * p[0]);
            for (int k = 0; k < nl; k++)
            {
                double u = p[1 + 2 * k], dl = p[2 + 2 * k];
                double d = Math.Sin(u), q = Math.Cos(u), cd = Math.Cos(dl), sd = Math.Sin(dl), a = q * cd, b = q * sd;
                double c = cth, s = sth, cs = c * s, c2s2 = c * c - s * s;
                var mt = new[,]
                {
                    { 0, -2 * d * s, 2 * d * c, 0 },
                    { -2 * d * s, -4 * cs * (1 - a), 2 * (1 - a) * c2s2, -2 * b * c },
                    { 2 * d * c, 2 * (1 - a) * c2s2, 4 * cs * (1 - a), -2 * b * s },
                    { 0, 2 * b * c, 2 * b * s, 0 },
                };
                var md = new[,] { { 0, c, s, 0 }, { c, 0, 0, 0 }, { s, 0, 0, 0 }, { 0, 0, 0, 0 } };
                var ma = new[,] { { 0, 0, 0, 0 }, { 0, s * s, -cs, 0 }, { 0, -cs, c * c, 0 }, { 0, 0, 0, 1 } };
                var mb = new[,] { { 0, 0, 0, 0 }, { 0, 0, 0, -s }, { 0, 0, 0, c }, { 0, s, -c, 0 } };
                var mu = new double[4, 4];
                var mdl = new double[4, 4];
                for (int i = 0; i < 4; i++)
                    for (int j = 0; j < 4; j++)
                    {
                        mu[i, j] = q * md[i, j] - d * (cd * ma[i, j] + sd * mb[i, j]);   // D = sin u, (a, b) = cos u·(cosδ, sinδ)
                        mdl[i, j] = -b * ma[i, j] + a * mb[i, j];
                    }
                dTheta[k] = Folded(mt, _c[k]);
                dU[k] = Folded(mu, _c[k]);
                dDelta[k] = Folded(mdl, _c[k]);
            }
            var jac = new double[_points.Count, free.Length];
            for (int f = 0; f < free.Length; f++)
            {
                int index = free[f];
                for (int n = 0; n < _points.Count; n++)
                {
                    var (k, i, j) = _points[n];
                    // The residual is measured − model.
                    jac[n, f] = index == 0 ? -dTheta[k][i, j]
                        : (index - 1) / 2 != k ? 0
                        : (index - 1) % 2 == 0 ? -dU[k][i, j] : -dDelta[k][i, j];
                }
            }
            return jac;
        }

        /// <summary>The matrix as the solve returns it: columns 1–3 as M[:, j] + M[:, 3]·c[j] (this model's M11 = 1 and m14 = 0,
        /// so the solved M11 is 1; linear, so derivatives fold the same way), and the fourth column M[:, 3] itself, for an LED
        /// solved for all 16 elements (whose c is 0).</summary>
        private static double[,] Folded(double[,] m, double[] c)
        {
            var f = new double[4, 4];
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 3; j++) f[i, j] = m[i, j] + m[i, 3] * c[j];
                f[i, 3] = m[i, 3];
            }
            return f;
        }

        /// <summary>Levenberg–Marquardt over the parameters in <paramref name="free"/> (the others held), in place; returns the
        /// iterations. A step is held to half a radian, so an angle that hardly matters can't be thrown far in one go.</summary>
        public int Minimize(double[] p, int[] free)
        {
            var r = Residuals(p);
            double cost = Dot(r, r), lambda = 1e-3;
            int iter = 0;
            while (iter < 200)
            {
                iter++;
                var jac = Jacobian(p, free);
                int n = r.Length, k = free.Length;
                var h = new double[k, k];
                var g = new double[k];
                for (int a = 0; a < k; a++)
                {
                    for (int i = 0; i < n; i++) g[a] += jac[i, a] * r[i];
                    for (int b = a; b < k; b++)
                    {
                        double sum = 0;
                        for (int i = 0; i < n; i++) sum += jac[i, a] * jac[i, b];
                        h[a, b] = h[b, a] = sum;
                    }
                }
                double maxDiag = Enumerable.Range(0, k).Max(a => h[a, a]);
                bool improved = false, converged = false;
                for (int attempt = 0; attempt < 12 && !improved; attempt++)
                {
                    var aug = new double[k, k + 1];
                    for (int a = 0; a < k; a++)
                    {
                        for (int b = 0; b < k; b++) aug[a, b] = h[a, b];
                        aug[a, a] += lambda * Math.Max(h[a, a], 1e-12 * maxDiag);
                        aug[a, k] = -g[a];
                    }
                    var step = SolveLinear(aug, k);
                    if (step is null) { lambda *= 10; continue; }
                    double big = step.Max(Math.Abs);
                    if (big > 0.5) for (int a = 0; a < k; a++) step[a] *= 0.5 / big;
                    var trial = (double[])p.Clone();
                    for (int a = 0; a < k; a++) trial[free[a]] += step[a];
                    var rt = Residuals(trial);
                    double ct = Dot(rt, rt);
                    if (double.IsFinite(ct) && ct < cost)
                    {
                        converged = cost - ct <= 1e-14 * ct || ct <= 1e-30 * n || Math.Min(big, 0.5) <= 1e-14;
                        Array.Copy(trial, p, p.Length);
                        r = rt;
                        cost = ct;
                        lambda = Math.Max(lambda / 10, 1e-15);
                        improved = true;
                    }
                    else lambda *= 10;
                }
                if (!improved || converged) break;
            }
            return iter;
        }

        /// <summary>The variances of the parameters in <paramref name="free"/>: (JᵀJ)⁻¹·SSR/(n − p), inverted with JᵀJ scaled to a
        /// unit diagonal (so a parameter that hardly matters doesn't spoil the others). One the data don't touch at all (a
        /// zero column) has infinite variance; NaN for every parameter where they can't be had.</summary>
        public double[] Variances(double[] p, int[] free)
        {
            var r = Residuals(p);
            var jac = Jacobian(p, free);
            int n = r.Length, k = free.Length;
            var variance = Enumerable.Repeat(double.NaN, k).ToArray();
            if (n <= k) return variance;
            double s2 = Dot(r, r) / (n - k);
            var norm = new double[k];
            for (int a = 0; a < k; a++)
            {
                double sum = 0;
                for (int i = 0; i < n; i++) sum += jac[i, a] * jac[i, a];
                norm[a] = Math.Sqrt(sum);
            }
            var used = Enumerable.Range(0, k).Where(a => norm[a] > 0).ToArray();
            foreach (int a in Enumerable.Range(0, k).Except(used)) variance[a] = double.PositiveInfinity;
            int m = used.Length;
            var cmat = new double[m, m];
            for (int a = 0; a < m; a++)
                for (int b = a; b < m; b++)
                {
                    double sum = 0;
                    for (int i = 0; i < n; i++) sum += jac[i, used[a]] * jac[i, used[b]];
                    cmat[a, b] = cmat[b, a] = sum / (norm[used[a]] * norm[used[b]]);
                }
            var inv = Invert(cmat, m);
            if (inv is null) return variance;
            for (int a = 0; a < m; a++) variance[used[a]] = inv[a, a] / (norm[used[a]] * norm[used[a]]) * s2;
            return variance;
        }

        /// <summary>The data determine parameter <paramref name="index"/> (an angle) when it is fitted with the ones in
        /// <paramref name="free"/>: its standard error (θ's doubled, the model being in 2θ) at most <see cref="UndeterminedAngle"/>.</summary>
        public bool Determines(double[] p, int[] free, int index)
        {
            int at = Array.IndexOf(free, index);
            if (at < 0) return false;   // not free: nothing determines it
            double v = Variances(p, free)[at];
            return (index == 0 ? 2 : 1) * Math.Sqrt(v) <= UndeterminedAngle;   // false for NaN too
        }

        private static double Dot(double[] a, double[] b)
        {
            double s = 0;
            for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
            return s;
        }

        /// <summary>Gaussian elimination with partial pivoting on a k × (k + 1) augmented matrix; null when singular.</summary>
        private static double[]? SolveLinear(double[,] a, int k)
        {
            for (int col = 0; col < k; col++)
            {
                int piv = col;
                for (int row = col + 1; row < k; row++)
                    if (Math.Abs(a[row, col]) > Math.Abs(a[piv, col])) piv = row;
                if (!(Math.Abs(a[piv, col]) > 1e-300)) return null;
                if (piv != col)
                    for (int j = 0; j <= k; j++) (a[col, j], a[piv, j]) = (a[piv, j], a[col, j]);
                for (int row = 0; row < k; row++)
                {
                    if (row == col) continue;
                    double f = a[row, col] / a[col, col];
                    if (f == 0) continue;
                    for (int j = col; j <= k; j++) a[row, j] -= f * a[col, j];
                }
            }
            var x = new double[k];
            for (int row = 0; row < k; row++) x[row] = a[row, k] / a[row, row];
            return x.All(double.IsFinite) ? x : null;
        }

        /// <summary>The inverse of a symmetric matrix with a unit diagonal (Gauss–Jordan, partial pivoting); null when it is
        /// singular to working precision.</summary>
        private static double[,]? Invert(double[,] c, int m)
        {
            var a = new double[m, 2 * m];
            for (int i = 0; i < m; i++)
            {
                for (int j = 0; j < m; j++) a[i, j] = c[i, j];
                a[i, m + i] = 1;
            }
            for (int col = 0; col < m; col++)
            {
                int piv = col;
                for (int row = col + 1; row < m; row++)
                    if (Math.Abs(a[row, col]) > Math.Abs(a[piv, col])) piv = row;
                if (!(Math.Abs(a[piv, col]) > 1e-13)) return null;
                if (piv != col)
                    for (int j = 0; j < 2 * m; j++) (a[col, j], a[piv, j]) = (a[piv, j], a[col, j]);
                double pv = a[col, col];
                for (int j = 0; j < 2 * m; j++) a[col, j] /= pv;
                for (int row = 0; row < m; row++)
                {
                    if (row == col) continue;
                    double f = a[row, col];
                    if (f == 0) continue;
                    for (int j = 0; j < 2 * m; j++) a[row, j] -= f * a[col, j];
                }
            }
            var inv = new double[m, m];
            for (int i = 0; i < m; i++)
                for (int j = 0; j < m; j++) inv[i, j] = a[i, m + j];
            return inv;
        }
    }
}
