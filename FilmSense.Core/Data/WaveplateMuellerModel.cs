#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Data;

/// <summary>
/// A waveplate as the sample model of a Mueller matrix measurement: a non-diattenuating elliptical retarder that dephases.
/// At each LED its matrix (normalized, M11 = 1) is M = [[1, 0, 0, 0], [0, A]], with the 3×3 block on S1, S2, S3
/// A = P + e·(cosΔ·(I − P) + sinΔ·K) = e·R + (1 − e)·P, where P = n·nᵀ and K = [[0, n3, −n2], [−n3, 0, n1], [n2, −n1, 0]]
/// (K·v = v × n): R, the rotation by Δ about the unit axis n on the Poincaré sphere, with the part perpendicular to n damped
/// by e = exp(−σ²/2). n and Δ are the direction and length of the retardance vector
/// Ω = δ·(cos2θ, sin2θ, 0) + (0, 0, γ), n = Ω/Δ, Δ = |Ω| (where Ω = 0, n is the linear axis (cos2θ, sin2θ, 0)): a homogeneous
/// plate's linear and circular retardances add as vectors. δ is the linear retardance with the fast axis at θ (θ in the source
/// polarizer's angles, as <see cref="PolarizerMuellerModel"/>'s; a positive δ is the component along θ leading, as a positive
/// Δ is p leading in the instrument's N, C, S); γ the circular retardance, an optical rotation of γ/2 (a positive γ turns the
/// polarization's azimuth by −γ/2: with δ = 0 the matrix is that model's frame rotation R(γ/2)); σ a spread of the retardance
/// across the beam (the plate's thickness varying over the spot, or the retardance across the LED's band): the incoherent
/// mix of retarders Δ ± σ about the same axis.
/// <para>
/// With γ = σ = 0 it is <see cref="PolarizerMuellerModel"/> at D = 0, all 16 elements: R(−θ)·M0·R(θ) with M0's retarding
/// block m33 = cosδ, m34 = sinδ, m43 = −sinδ, m44 = cosδ. θ is one axis for every LED, or with axis dispersion θ + Δθ at each
/// (<see cref="AxisOffsetDeg"/>). The model exists only at the LEDs it was fitted at (<see cref="WaveplateFit"/>).
/// </para>
/// </summary>
public sealed class WaveplateMuellerModel : IMuellerModel
{
    private readonly double[][,] _matrices;

    public WaveplateMuellerModel(double[] wavelengths, double thetaDeg, double[] deltaDeg, double[] gammaDeg, double[] sigmaDeg,
        double[]? axisOffsetDeg = null)
    {
        Wavelengths = wavelengths;
        ThetaDeg = thetaDeg;
        DeltaDeg = deltaDeg;
        GammaDeg = gammaDeg;
        SigmaDeg = sigmaDeg;
        AxisOffsetDeg = axisOffsetDeg ?? new double[wavelengths.Length];
        _matrices = Enumerable.Range(0, wavelengths.Length)
            .Select(k => Matrix(thetaDeg + AxisOffsetDeg[k], deltaDeg[k], gammaDeg[k], sigmaDeg[k])).ToArray();
    }

    /// <summary>The LEDs the model was fitted at.</summary>
    public double[] Wavelengths { get; }

    /// <summary>The fast axis (deg), in (−90, 90]: with axis dispersion the LEDs' mean.</summary>
    public double ThetaDeg { get; }

    /// <summary>Per LED, the axis offset Δθ (deg) from <see cref="ThetaDeg"/>: 0 without axis dispersion; with it, summing to 0
    /// over the LEDs that have their own axis (the others 0).</summary>
    public double[] AxisOffsetDeg { get; }

    /// <summary>Per LED, the linear retardance δ (deg): continuous from LED to LED, so it may run past 180° (a short wavelength)
    /// and below 0°.</summary>
    public double[] DeltaDeg { get; }

    /// <summary>Per LED, the circular retardance γ (deg): twice the optical rotation.</summary>
    public double[] GammaDeg { get; }

    /// <summary>Per LED, the retardance spread σ (deg, ≥ 0): the perpendicular part is damped by exp(−σ²/2).</summary>
    public double[] SigmaDeg { get; }

    /// <summary>LED <paramref name="k"/>'s retardation (nm): δ/360°·λ.</summary>
    public double RetardationNm(int k) => DeltaDeg[k] / 360 * Wavelengths[k];

    /// <summary>LED <paramref name="k"/>'s optical rotation (deg): γ/2 (the azimuth turns by −γ/2).</summary>
    public double OpticalRotationDeg(int k) => GammaDeg[k] / 2;

    /// <summary>LED <paramref name="k"/>'s depolarization, 1 − exp(−σ²/2): the share of the polarization perpendicular to the
    /// axis that is lost.</summary>
    public double Depolarization(int k) => OneMinusCoherence(SigmaDeg[k] * Math.PI / 180);

    public double Element(int k, int row, int col) => _matrices[k][row, col];

    /// <summary>The 4×4 matrix (normalized, M11 = 1) at axis <paramref name="thetaDeg"/>, linear retardance
    /// <paramref name="deltaDeg"/>, circular retardance <paramref name="gammaDeg"/> and retardance spread <paramref name="sigmaDeg"/>.</summary>
    public static double[,] Matrix(double thetaDeg, double deltaDeg, double gammaDeg, double sigmaDeg)
    {
        const double rad = Math.PI / 180;
        return MatrixRad(thetaDeg * rad, deltaDeg * rad, gammaDeg * rad, Coherence(sigmaDeg * rad));
    }

    /// <summary>The 4×4 matrix with the angles in radians and the damping e itself.</summary>
    internal static double[,] MatrixRad(double theta, double delta, double gamma, double e)
    {
        var (n, length) = Axis(theta, delta, gamma);
        double cd = Math.Cos(length), sd = Math.Sin(length);
        var k = Cross(n);
        var m = new double[4, 4];
        m[0, 0] = 1;
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                m[i + 1, j + 1] = n[i] * n[j] + e * (cd * ((i == j ? 1 : 0) - n[i] * n[j]) + sd * k[i, j]);
        return m;
    }

    /// <summary>The damping of the perpendicular part, e = exp(−σ²/2) (σ in radians).</summary>
    internal static double Coherence(double sigma) => Math.Exp(-sigma * sigma / 2);

    /// <summary>1 − exp(−σ²/2), without the rounding of the subtraction for a small σ.</summary>
    internal static double OneMinusCoherence(double sigma)
    {
        double x = sigma * sigma / 2;
        return x < 1e-5 ? x * (1 - x / 2 * (1 - x / 3)) : 1 - Math.Exp(-x);
    }

    /// <summary>The retardance vector's direction n and length Δ, Ω = δ·(cos2θ, sin2θ, 0) + (0, 0, γ); where Ω = 0 the linear
    /// axis (cos2θ, sin2θ, 0) and 0.</summary>
    internal static (double[] N, double Length) Axis(double theta, double delta, double gamma)
    {
        double c = Math.Cos(2 * theta), s = Math.Sin(2 * theta);
        double o1 = delta * c, o2 = delta * s;
        double length = Math.Sqrt(o1 * o1 + o2 * o2 + gamma * gamma);
        return length > 0 ? (new[] { o1 / length, o2 / length, gamma / length }, length) : (new[] { c, s, 0.0 }, 0);
    }

    /// <summary>K(v) = [[0, v3, −v2], [−v3, 0, v1], [v2, −v1, 0]]: K(v)·x = x × v, the retarder's sense (with v = n and
    /// e = 1, A = exp(Δ·K(n))).</summary>
    internal static double[,] Cross(double[] v) => new[,] { { 0, v[2], -v[1] }, { -v[2], 0, v[0] }, { v[1], -v[0], 0 } };
}

/// <summary>
/// The waveplate model (<see cref="WaveplateMuellerModel"/>) fitted to a Mueller matrix measurement: one fast axis θ for every
/// LED (with axis dispersion, θ + Δθ at each), and at each a linear retardance δ, a circular retardance γ and a retardance
/// spread σ, by unweighted least squares of the measured elements per LED other than m11 (normalized to M11) against the
/// model's as the measurement's solve returns them, exactly as <see cref="PolarizerFit"/> does: at an LED solved for 12
/// elements its 11, with the model's fourth column folded in (<see cref="MuellerData.FoldedElement"/>); at one solved for all
/// 16 (a source waveplate run) its 15. Over every LED that was solved and whose fold-in is known.
/// <para>
/// Start: θ scanned in 1° steps, at each angle every LED's δ from its matrix turned to it (m33' and m43', with m44 and m34'
/// where the fourth column is measured: e·cosδ and e·sinδ), γ = 0, σ from e (where the dephasing is fitted); the angle whose
/// starting values, that σ included, fit best is kept. Then Levenberg–Marquardt with θ held: first δ and γ alone (σ = 0),
/// then σ too (from its start) at each LED whose retardance (linear and circular)
/// stands out of its noise (‖R(Ω) − I‖ = 2√2·|sin(Δ/2)| more than <see cref="RetardanceNoiseMultiple"/> times the LED's noise, its
/// solve's residual, <see cref="MuellerData.Residual"/>, or where the solve had no spare positions its own rms misfit; from
/// e = √((e·cosδ)² + (e·sinδ)²) at the start), elsewhere σ = 0 (no retardance: nothing to dephase, no axis to dephase about).
/// θ is freed only where the data determine it: some LED's linear retardance clearly above its noise
/// (‖A(δ) − A(0)‖ = 2√2·e·|sin(δ/2)| more than <see cref="AxisNoiseMultiple"/> times it) and θ's standard error allowing
/// (2σθ ≤ 1/3 rad); otherwise θ stays at its starting value, reported undetermined. Axis dispersion (an option, off by
/// default): each LED whose linear retardance is clearly above its noise gets its own axis θ + Δθ, the Δθ summing to 0 over
/// them (θ their mean); the others keep θ.
/// </para>
/// <para>
/// The same matrices have many descriptions: θ + 90° with −δ (γ the same); at an LED, Ω·(1 + 2πj/Δ) for any whole j (δ and γ
/// scaled together: a turn of 360° more about the same axis). The one reported: θ in (−90°, 90°] with δ in [0°, 180°] at the
/// middle LED (or, where the sign of its linear retardance doesn't stand out, sinΔ·δ/Δ, its m34' at θ, within
/// <see cref="ClearlyNonZero"/> standard errors of 0: a half-wave or no linear retardance, at the nearest LED where it does;
/// with none, θ in (−45°, 45°]); from that LED out, each LED's Ω the one nearest its neighbour's, so δ runs on continuously
/// (a zero-order plate's δ past 180° at a short wavelength reads as such, not wrapped). For a plate whose retardance at the
/// middle LED is over 180° (a multi-order one), θ is then its slow axis.
/// </para>
/// Standard errors are (JᵀJ)⁻¹·SSR/(n − p) at the reported parameters, with e = exp(−σ²/2) in place of σ (the depolarization
/// 1 − e is linear in the data; σ's own is propagated from it, and is no use where the depolarization is within its error of 0).
/// </summary>
public sealed class WaveplateFit
{
    /// <summary>The fitted model, at the LEDs that were fitted (θ at its starting value where undetermined).</summary>
    public WaveplateMuellerModel Model { get; private init; } = null!;

    /// <summary>The measurement's LED index for each of the model's wavelengths.</summary>
    public int[] Leds { get; private init; } = Array.Empty<int>();

    public double ThetaDeg => Model.ThetaDeg;

    /// <summary>θ's standard error (deg); NaN where undetermined.</summary>
    public double ThetaErrorDeg { get; private init; }

    public bool ThetaDetermined { get; private init; }

    /// <summary>The middle LED (an index into the model's wavelengths): the one a summary quotes δ at, and where δ is in
    /// [0°, 180°] unless it is a half-wave or none there.</summary>
    public int ReferenceIndex { get; private init; }

    /// <summary>Per LED (parallel to the model's wavelengths), the standard errors of δ (deg) and of the retardation (nm).</summary>
    public double[] DeltaErrorDeg { get; private init; } = Array.Empty<double>();
    public double[] RetardationErrorNm { get; private init; } = Array.Empty<double>();

    /// <summary>Per LED, γ's standard error (deg); NaN where γ wasn't fitted (held at 0).</summary>
    public double[] GammaErrorDeg { get; private init; } = Array.Empty<double>();

    /// <summary>Per LED, the depolarization's standard error (of 1 − e, e = exp(−σ²/2)); NaN where σ wasn't fitted (held at 0).</summary>
    public double[] DepolarizationError { get; private init; } = Array.Empty<double>();

    /// <summary>Per LED, σ's standard error (deg), from the depolarization's (σ_e/(σ·e)): infinite at σ = 0, and too large to mean
    /// much wherever it is above σ itself (the depolarization within its error of 0); NaN where σ wasn't fitted.</summary>
    public double[] SigmaErrorDeg { get; private init; } = Array.Empty<double>();

    /// <summary>Per LED, σ was fitted there: where the LED's retardance (linear and circular) stands out of its noise
    /// (‖R(Ω) − I‖ = 2√2·|sin(Δ/2)| more than <see cref="RetardanceNoiseMultiple"/> times it). Elsewhere σ is 0: with no retardance
    /// there is nothing to dephase, and no axis to dephase about.</summary>
    public bool[] Dephased { get; private init; } = Array.Empty<bool>();

    /// <summary>Axis dispersion was asked for.</summary>
    public bool AxisDispersion { get; private init; }

    /// <summary>Per LED, its own axis θ + Δθ was fitted (axis dispersion, at an LED whose linear retardance is clearly above its
    /// noise); false: θ.</summary>
    public bool[] OwnAxis { get; private init; } = Array.Empty<bool>();

    /// <summary>Per LED, Δθ's standard error (deg); NaN where the LED has no axis of its own.</summary>
    public double[] AxisOffsetErrorDeg { get; private init; } = Array.Empty<double>();

    /// <summary>γ was fitted (false: held at 0, for comparison).</summary>
    public bool FitsCircular { get; private init; }

    /// <summary>σ was fitted (false: held at 0, for comparison).</summary>
    public bool FitsDephasing { get; private init; }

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

    /// <summary>The largest standard error (rad) of 2θ that still counts as determined: the vector defining the axis at least
    /// three standard errors long.</summary>
    public const double UndeterminedAngle = 1.0 / 3;

    /// <summary>How many times an LED's noise its linear retardance (‖A(δ) − A(0)‖) must exceed, at one LED at least, for θ to
    /// count as determined; and at an LED, for it to get its own axis with axis dispersion. As
    /// <see cref="PolarizerFit.AxisNoiseMultiple"/>, and for the same reason: every LED is tried, and each LED's noise is itself
    /// an estimate, so noise alone now and then passes a lower one at some LED (at 3, noise-only air read θ as determined in
    /// about one run in 75).</summary>
    public const double AxisNoiseMultiple = 5;

    /// <summary>How many times an LED's noise its retardance (‖R(Ω) − I‖) must exceed for σ to be fitted there (an LED's own
    /// decision: noise alone passing it costs no more than a σ fitted to the noise).</summary>
    public const double RetardanceNoiseMultiple = 3;

    /// <summary>How many standard errors from 0 an LED's linear-retardance sign, sinΔ·δ/Δ, must be for it to choose between θ and
    /// θ + 90°.</summary>
    public const double ClearlyNonZero = 5;

    /// <summary>Below this a linear-retardance sign is 0 whatever its standard error (noise-free data, whose standard errors are
    /// rounding).</summary>
    private const double Resolution = 1e-9;

    /// <summary>
    /// Fits the model to <paramref name="data"/>; null with no solved LED. <paramref name="axisDispersion"/>: each LED whose
    /// linear retardance is clearly above its noise its own axis (off by default: the instrument's own frame turns a little
    /// from LED to LED, and with this on that turn is fitted as the sample's axis dispersion). For comparison:
    /// <paramref name="circular"/> false holds γ at 0, <paramref name="dephasing"/> false σ at 0, and <paramref name="foldIn"/>
    /// false compares the model's elements without the fourth column's fold-in.
    /// </summary>
    public static WaveplateFit? Fit(MuellerData data, bool axisDispersion = false, bool circular = true, bool dephasing = true, bool foldIn = true)
    {
        // Every solved LED; with the fold-in, those whose fold-in is known (as PolarizerFit).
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
        int np = Problem.Size(nl);

        // Starting values at an axis θ0: each LED's matrix turned to it, R(θ0)·m·R(−θ0), is a retarder along S1 there, so
        // e·cosδ = m33' (= m44) and e·sinδ = −m43' (= m34'); γ = 0 (a waveplate's is small); σ from e (for when it is freed).
        double[] Start(double theta0)
        {
            var start = new double[np];
            start[0] = theta0;
            for (int k = 0; k < nl; k++)
            {
                var t = Turned(y[k], theta0);
                double ec = t[2, 2], es = -t[3, 2];
                if (t.GetLength(1) == MuellerData.AllColumns && double.IsFinite(t[3, 3]) && double.IsFinite(t[2, 3]))
                {
                    ec = (ec + t[3, 3]) / 2;
                    es = (es + t[2, 3]) / 2;
                }
                if (!double.IsFinite(ec) || !double.IsFinite(es)) { ec = 1; es = 0; }
                start[Problem.Delta(k)] = Math.Atan2(es, ec);
                // Never exactly 0: σ's derivative vanishes there, and the fit couldn't leave it.
                double e0 = Math.Clamp(Math.Sqrt(ec * ec + es * es), 1e-6, 1 - 1e-4);
                start[Problem.Sigma(k)] = dephasing ? Math.Sqrt(-2 * Math.Log(e0)) : 0;
            }
            return start;
        }
        var p = Start(-Math.PI / 2);
        double startCost = problem.Cost(p);
        for (int deg = -89; deg < 90; deg++)
        {
            var trial = Start(deg * Math.PI / 180);
            double cost = problem.Cost(trial);
            if (cost < startCost) { startCost = cost; p = trial; }
        }
        // σ held at 0 at first: there the model is smooth in δ and γ everywhere, no retardance included (with σ > 0 and none,
        // the part kept, (1 − e)·n·nᵀ, would turn with the direction of a vanishing Ω).
        var sigma0 = Enumerable.Range(0, nl).Select(k => p[Problem.Sigma(k)]).ToArray();
        for (int k = 0; k < nl; k++) p[Problem.Sigma(k)] = 0;

        // Each LED's noise: its solve's residual (relative to M11); where the solve had no spare positions, the LED's own rms
        // misfit at the parameters tested (as PolarizerFit).
        var residual = leds.Select(m => m < data.Residual.Length ? data.Residual[m] : double.NaN).ToArray();
        double[] Noise(double[] q)
        {
            if (residual.All(double.IsFinite)) return residual;
            var rms = problem.LedRms(q);
            return Enumerable.Range(0, nl).Select(k => double.IsFinite(residual[k]) ? residual[k] : rms[k]).ToArray();
        }
        // The LEDs whose linear retardance stands out of their noise (what makes the axis matter there); and whose retardance,
        // linear and circular, does (what σ, a spread of the retardance about its axis, needs: with none there is nothing to
        // dephase).
        int[] Above(double[] q, Func<double[], int, double> distance, double multiple)
        {
            var noise = Noise(q);
            return Enumerable.Range(0, nl).Where(k => distance(q, k) > multiple * noise[k]).ToArray();
        }
        int[] Anisotropic(double[] q) => Above(q, LinearDistance, AxisNoiseMultiple);
        bool AxisDetermined(double[] q, int[] with) => Anisotropic(q).Length > 0 && problem.Determines(q, with, 0);
        int[] PerLed(int[] dephased) => Enumerable.Range(0, nl).SelectMany(k => new[] { Problem.Delta(k) }
            .Concat(circular ? new[] { Problem.Gamma(k) } : Array.Empty<int>())
            .Concat(dephased.Contains(k) ? new[] { Problem.Sigma(k) } : Array.Empty<int>())).ToArray();

        // 1. θ held at its starting value and σ at 0; 2. σ freed where there is retardance to dephase; 3. θ freed only when
        // the data determine it; 4. with axis dispersion, each LED whose linear retardance stands out its own axis.
        var perLed = PerLed(Array.Empty<int>());
        int iterations = problem.Minimize(p, perLed);
        var dephased = dephasing ? Above(p, RetardanceDistance, RetardanceNoiseMultiple) : Array.Empty<int>();
        if (dephased.Length > 0)
        {
            foreach (int k in dephased) p[Problem.Sigma(k)] = sigma0[k];
            perLed = PerLed(dephased);
            iterations += problem.Minimize(p, perLed);
        }
        var withTheta = new[] { 0 }.Concat(perLed).ToArray();
        var free = perLed;
        bool thetaFree = false;
        if (AxisDetermined(p, withTheta))
        {
            var p2 = (double[])p.Clone();
            iterations += problem.Minimize(p2, withTheta);
            if (AxisDetermined(p2, withTheta))
            {
                p = p2;
                free = withTheta;
                thetaFree = true;
            }
        }
        if (axisDispersion && thetaFree && Anisotropic(p) is { Length: >= 2 } own)
        {
            problem.Dispersing = own;
            var withAxes = withTheta.Concat(own.Take(own.Length - 1).Select(problem.Offset)).ToArray();
            var p3 = (double[])p.Clone();
            iterations += problem.Minimize(p3, withAxes);
            if (AxisDetermined(p3, withAxes))
            {
                p = p3;
                free = withAxes;
            }
            else problem.Dispersing = Array.Empty<int>();   // a borderline case: back to one axis
        }

        // The reported description (see the class). First each LED's Ω the shortest (|Ω| ≤ 180°), and θ or θ + 90° by the
        // sign of its linear retardance at the middle LED, or the nearest one where that sign stands out: sinΔ·δ/Δ, the
        // retarder's m34' at θ (its sign is δ's, and it is 0 at a half-wave, where θ and θ + 90° are the same matrix, and with
        // no linear retardance).
        var lam = leds.Select(m => data.Wavelengths[m]).ToArray();
        var order = Enumerable.Range(0, nl).OrderBy(k => lam[k]).ToArray();
        int mid = (nl - 1) / 2;
        double theta = p[0];
        var dl = new double[nl];
        var gm = new double[nl];
        for (int k = 0; k < nl; k++) (dl[k], gm[k]) = Shortest(p[Problem.Delta(k)], p[Problem.Gamma(k)]);
        var shortest = (double[])p.Clone();
        for (int k = 0; k < nl; k++)
        {
            shortest[Problem.Delta(k)] = dl[k];
            shortest[Problem.Gamma(k)] = gm[k];
        }
        var cov0 = problem.Covariance(shortest, free);
        double Cov0(int a, int b) => cov0 is not null && Array.IndexOf(free, a) is int ia and >= 0 && Array.IndexOf(free, b) is int ib and >= 0
            ? cov0[ia, ib] : double.NaN;
        int anchor = -1;
        for (int step = 0; step < nl && anchor < 0; step++)
        {
            int pos = mid + ((step & 1) == 1 ? (step + 1) / 2 : -(step / 2));   // the middle, then out from it
            if (pos < 0 || pos >= nl) continue;
            int k = order[pos];
            var (q, dqd, dqg) = Signature(dl[k], gm[k]);
            int id = Problem.Delta(k), ig = Problem.Gamma(k);
            double variance = dqd * dqd * Cov0(id, id) + (circular ? 2 * dqd * dqg * Cov0(id, ig) + dqg * dqg * Cov0(ig, ig) : 0);
            if (Math.Abs(q) > Resolution && Math.Abs(q) > ClearlyNonZero * Math.Sqrt(variance))   // false for NaN
                anchor = k;
        }
        bool flip = anchor >= 0 ? Signature(dl[anchor], gm[anchor]).Q < 0 : !(Wrap(theta, Math.PI) > -Math.PI / 4 && Wrap(theta, Math.PI) <= Math.PI / 4);
        if (flip)
        {
            theta += Math.PI / 2;
            for (int k = 0; k < nl; k++) dl[k] = -dl[k];
        }
        // Then out from that LED (or the middle), each LED's Ω the one nearest its neighbour's: δ continuous.
        int start = anchor >= 0 ? Array.IndexOf(order, anchor) : mid;
        for (int pos = start + 1; pos < nl; pos++)
            (dl[order[pos]], gm[order[pos]]) = Nearest(dl[order[pos]], gm[order[pos]], dl[order[pos - 1]], gm[order[pos - 1]]);
        for (int pos = start - 1; pos >= 0; pos--)
            (dl[order[pos]], gm[order[pos]]) = Nearest(dl[order[pos]], gm[order[pos]], dl[order[pos + 1]], gm[order[pos + 1]]);
        theta = Wrap(theta, Math.PI);

        var final = (double[])p.Clone();
        final[0] = theta;
        for (int k = 0; k < nl; k++)
        {
            final[Problem.Delta(k)] = dl[k];
            final[Problem.Gamma(k)] = gm[k];
            final[Problem.Sigma(k)] = Math.Abs(p[Problem.Sigma(k)]);
        }

        // Standard errors at the reported parameters, e in place of σ.
        var cov = problem.Covariance(final, free);
        double Cov(int a, int b) => cov is not null && Array.IndexOf(free, a) is int ia and >= 0 && Array.IndexOf(free, b) is int ib and >= 0
            ? cov[ia, ib] : double.NaN;
        const double toDeg = 180 / Math.PI;
        var own2 = problem.Dispersing;
        var ownAxis = Enumerable.Range(0, nl).Select(k => own2.Contains(k)).ToArray();
        var offsetErr = new double[nl];
        for (int k = 0; k < nl; k++)
        {
            if (!ownAxis[k]) { offsetErr[k] = double.NaN; continue; }
            if (k != own2[^1]) { offsetErr[k] = Math.Sqrt(Cov(problem.Offset(k), problem.Offset(k))) * toDeg; continue; }
            // The last one is minus the sum of the others.
            double sum = 0;
            foreach (int a in own2.Take(own2.Length - 1))
                foreach (int b in own2.Take(own2.Length - 1))
                    sum += Cov(problem.Offset(a), problem.Offset(b));
            offsetErr[k] = Math.Sqrt(sum) * toDeg;
        }
        var deltaErr = Enumerable.Range(0, nl).Select(k => Math.Sqrt(Cov(Problem.Delta(k), Problem.Delta(k))) * toDeg).ToArray();
        var gammaErr = Enumerable.Range(0, nl).Select(k => circular ? Math.Sqrt(Cov(Problem.Gamma(k), Problem.Gamma(k))) * toDeg : double.NaN).ToArray();
        var isDephased = Enumerable.Range(0, nl).Select(k => dephased.Contains(k)).ToArray();
        var depolErr = Enumerable.Range(0, nl).Select(k => isDephased[k] ? Math.Sqrt(Cov(Problem.Sigma(k), Problem.Sigma(k))) : double.NaN).ToArray();
        var sigma = Enumerable.Range(0, nl).Select(k => final[Problem.Sigma(k)]).ToArray();
        var sigmaErr = Enumerable.Range(0, nl).Select(k => !isDephased[k] ? double.NaN
            : sigma[k] > 0 ? depolErr[k] / (sigma[k] * WaveplateMuellerModel.Coherence(sigma[k])) * toDeg : double.PositiveInfinity).ToArray();

        var r = problem.Residuals(final);
        var finalOffsets = problem.Offsets(final);
        return new WaveplateFit
        {
            Model = new WaveplateMuellerModel(lam, theta * toDeg, dl.Select(v => v * toDeg).ToArray(), gm.Select(v => v * toDeg).ToArray(),
                sigma.Select(v => v * toDeg).ToArray(), finalOffsets.Select(v => v * toDeg).ToArray()),
            Leds = leds,
            ThetaErrorDeg = thetaFree ? Math.Sqrt(Cov(0, 0)) * toDeg : double.NaN,
            ThetaDetermined = thetaFree,
            ReferenceIndex = order[mid],
            DeltaErrorDeg = deltaErr,
            RetardationErrorNm = Enumerable.Range(0, nl).Select(k => deltaErr[k] / 360 * lam[k]).ToArray(),
            GammaErrorDeg = gammaErr,
            DepolarizationError = depolErr,
            SigmaErrorDeg = sigmaErr,
            Dephased = isDephased,
            AxisDispersion = axisDispersion,
            OwnAxis = ownAxis,
            AxisOffsetErrorDeg = offsetErr,
            FitsCircular = circular,
            FitsDephasing = dephasing,
            Rms = problem.LedRms(final),
            OverallRms = Math.Sqrt(r.Sum(v => v * v) / r.Length),
            Points = r.Length,
            Parameters = free.Length,
            Iterations = iterations,
            UsesFoldIn = foldIn,
        };
    }

    /// <summary>LED <paramref name="k"/>'s linear retardance as a distance in the matrix, ‖A(δ) − A(0)‖ = 2√2·e·|sin(δ/2)| (with
    /// γ = 0; the same at any axis): what makes the axis matter there.</summary>
    private static double LinearDistance(double[] p, int k) =>
        2 * Math.Sqrt(2) * WaveplateMuellerModel.Coherence(p[Problem.Sigma(k)]) * Math.Abs(Math.Sin(p[Problem.Delta(k)] / 2));

    /// <summary>LED <paramref name="k"/>'s whole retardance (linear and circular) as a distance in the matrix,
    /// ‖R(Ω) − I‖ = 2√2·|sin(Δ/2)| (σ = 0): what a spread of the retardance about its axis needs.</summary>
    private static double RetardanceDistance(double[] p, int k)
    {
        double d = p[Problem.Delta(k)], g = p[Problem.Gamma(k)];
        return 2 * Math.Sqrt(2) * Math.Abs(Math.Sin(Math.Sqrt(d * d + g * g) / 2));
    }

    /// <summary>The sign of a shortest (|Ω| ≤ π) description's linear retardance, as the matrix shows it: q = sinΔ·δ/Δ (the
    /// retarder's m34' at its axis, e = 1), and q's derivatives with respect to δ and γ. q has δ's sign, and is 0 at a
    /// half-wave (θ and θ + 90° the same matrix there) and with no linear retardance.</summary>
    private static (double Q, double DDelta, double DGamma) Signature(double delta, double gamma)
    {
        double length = Math.Sqrt(delta * delta + gamma * gamma);
        if (!(length > 0)) return (0, 1, 0);
        double c = delta / length, s = gamma / length, sinc = Math.Sin(length) / length, cos = Math.Cos(length);
        return (delta * sinc, cos * c * c + sinc * s * s, c * s * (cos - sinc));
    }

    /// <summary>The shortest of (δ, γ)'s equivalent descriptions, Ω·(1 + 2πj/Δ) with |Ω| ≤ π (a full turn less about the axis).</summary>
    private static (double Delta, double Gamma) Shortest(double delta, double gamma)
    {
        double length = Math.Sqrt(delta * delta + gamma * gamma);
        if (!(length > Math.PI)) return (delta, gamma);
        double scale = (length - 2 * Math.PI * Math.Round(length / (2 * Math.PI))) / length;
        return (delta * scale, gamma * scale);
    }

    /// <summary>Of (δ, γ)'s equivalent descriptions Ω·(1 + 2πj/Δ), the one nearest (<paramref name="toDelta"/>,
    /// <paramref name="toGamma"/>): the neighbouring LED's.</summary>
    private static (double Delta, double Gamma) Nearest(double delta, double gamma, double toDelta, double toGamma)
    {
        double length = Math.Sqrt(delta * delta + gamma * gamma);
        if (!(length > 0)) return (delta, gamma);
        // Along the axis the descriptions are (length + 2πj)·u, u = Ω/|Ω|; the target's projection on u picks j.
        double ud = delta / length, ug = gamma / length, along = toDelta * ud + toGamma * ug;
        double j0 = Math.Round((along - length) / (2 * Math.PI));
        (double, double) best = (delta, gamma);
        double bestDistance = double.PositiveInfinity;
        for (double j = j0 - 1; j <= j0 + 1; j++)
        {
            double l = length + 2 * Math.PI * j, d = l * ud, g = l * ug;
            double distance = (d - toDelta) * (d - toDelta) + (g - toGamma) * (g - toGamma);
            if (distance < bestDistance) { bestDistance = distance; best = (d, g); }
        }
        return best;
    }

    /// <summary><paramref name="value"/> wrapped into (−period/2, period/2].</summary>
    private static double Wrap(double value, double period)
    {
        double w = value - period * Math.Floor(value / period + 0.5);   // [−period/2, period/2)
        return w <= -period / 2 ? w + period : w;
    }

    /// <summary>The measured matrix turned to an axis at <paramref name="theta"/> (rad): R(θ)·m·R(−θ), over its measured columns
    /// (3, or 4 where all 16 elements were measured).</summary>
    private static double[,] Turned(double[,] m, double theta)
    {
        int ncol = m.GetLength(1);
        double c = Math.Cos(2 * theta), s = Math.Sin(2 * theta);
        var cols = new double[4, ncol];
        for (int i = 0; i < 4; i++)
        {
            cols[i, 0] = m[i, 0];
            cols[i, 1] = c * m[i, 1] + s * m[i, 2];
            cols[i, 2] = -s * m[i, 1] + c * m[i, 2];
            if (ncol > 3) cols[i, 3] = m[i, 3];
        }
        var t = new double[4, ncol];
        for (int j = 0; j < ncol; j++)
        {
            t[0, j] = cols[0, j];
            t[1, j] = c * cols[1, j] + s * cols[2, j];
            t[2, j] = -s * cols[1, j] + c * cols[2, j];
            t[3, j] = cols[3, j];
        }
        return t;
    }

    /// <summary>
    /// The least-squares problem: parameters p = (θ; per LED k δ, γ, σ at 1 + 3k, 2 + 3k, 3 + 3k; per LED its axis offset at
    /// 1 + 3·nl + k), angles in radians; residuals measured − model (folded) at the fitted elements. With axis dispersion
    /// (<see cref="Dispersing"/>) the dispersing LEDs but the last have their offsets as parameters, the last takes minus their
    /// sum; every other LED's is 0.
    /// </summary>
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

        private int Leds => _y.Length;

        public static int Size(int nl) => 1 + 4 * nl;
        public static int Delta(int k) => 1 + 3 * k;
        public static int Gamma(int k) => 2 + 3 * k;
        public static int Sigma(int k) => 3 + 3 * k;
        public int Offset(int k) => 1 + 3 * Leds + k;

        /// <summary>The LEDs with an axis of their own (axis dispersion); none: one axis.</summary>
        public int[] Dispersing { get; set; } = Array.Empty<int>();

        /// <summary>Each LED's axis offset Δθ: the dispersing LEDs' own (the last minus the others' sum), 0 elsewhere.</summary>
        public double[] Offsets(double[] p)
        {
            var off = new double[Leds];
            var own = Dispersing;
            if (own.Length < 2) return off;
            double sum = 0;
            for (int i = 0; i < own.Length - 1; i++)
            {
                off[own[i]] = p[Offset(own[i])];
                sum += off[own[i]];
            }
            off[own[^1]] = -sum;
            return off;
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

        public double[] Residuals(double[] p)
        {
            var off = Offsets(p);
            var folded = new double[Leds][,];
            for (int k = 0; k < Leds; k++)
                folded[k] = Folded(WaveplateMuellerModel.MatrixRad(p[0] + off[k], p[Delta(k)], p[Gamma(k)],
                    WaveplateMuellerModel.Coherence(p[Sigma(k)])), _c[k]);
            var r = new double[_points.Count];
            for (int n = 0; n < r.Length; n++)
            {
                var (k, i, j) = _points[n];
                r[n] = _y[k][i, j] - folded[k][i, j];
            }
            return r;
        }

        /// <summary>The residuals' derivatives (n × free) with respect to the parameters in <paramref name="free"/>; with
        /// <paramref name="inCoherence"/> with respect to each LED's e = exp(−σ²/2) in place of σ.</summary>
        public double[,] Jacobian(double[] p, int[] free, bool inCoherence = false)
        {
            int nl = Leds;
            var off = Offsets(p);
            var dTheta = new double[nl][,];
            var dDelta = new double[nl][,];
            var dGamma = new double[nl][,];
            var dSigma = new double[nl][,];
            for (int k = 0; k < nl; k++)
            {
                var (t, d, g, s) = Derivatives(p[0] + off[k], p[Delta(k)], p[Gamma(k)], p[Sigma(k)], inCoherence);
                dTheta[k] = Folded(t, _c[k]);
                dDelta[k] = Folded(d, _c[k]);
                dGamma[k] = Folded(g, _c[k]);
                dSigma[k] = Folded(s, _c[k]);
            }
            var own = Dispersing;
            int last = own.Length >= 2 ? own[^1] : -1;
            var jac = new double[_points.Count, free.Length];
            for (int f = 0; f < free.Length; f++)
            {
                int index = free[f];
                for (int n = 0; n < _points.Count; n++)
                {
                    var (k, i, j) = _points[n];
                    double v;
                    if (index == 0) v = dTheta[k][i, j];
                    else if (index < 1 + 3 * nl)
                    {
                        int led = (index - 1) / 3, which = (index - 1) % 3;
                        v = led != k ? 0 : which == 0 ? dDelta[k][i, j] : which == 1 ? dGamma[k][i, j] : dSigma[k][i, j];
                    }
                    else
                    {
                        // An axis offset: its LED's own axis, and the last dispersing LED's against it.
                        int led = index - 1 - 3 * nl;
                        v = k == led ? dTheta[k][i, j] : k == last ? -dTheta[k][i, j] : 0;
                    }
                    jac[n, f] = -v;   // the residual is measured − model
                }
            }
            return jac;
        }

        /// <summary>
        /// The 4×4 matrix's derivatives at one LED with respect to its axis θ, δ, γ and σ (or e). With A = e·cosΔ·I +
        /// (1 − e·cosΔ)·n·nᵀ + e·sinΔ·K(n): ∂A/∂Ω_a = e·n_a·(−sinΔ·(I − P) + cosΔ·K(n)) + f1·(t·nᵀ + n·tᵀ) + f2·K(t),
        /// t = e_a − n_a·n, f1 = (1 − e·cosΔ)/Δ, f2 = e·sinΔ/Δ (at Ω = 0: 0 and e, the axis held where there is no retardance);
        /// Ω = δ·(c, s, 0) + (0, 0, γ) gives ∂Ω/∂δ = (c, s, 0), ∂Ω/∂γ = (0, 0, 1), ∂Ω/∂θ = 2δ·(−s, c, 0); ∂A/∂e = cosΔ·(I − P) +
        /// sinΔ·K(n) and ∂A/∂σ = −σ·e·∂A/∂e.
        /// </summary>
        private static (double[,] Theta, double[,] Delta, double[,] Gamma, double[,] Sigma) Derivatives(double theta, double delta,
            double gamma, double sigma, bool inCoherence)
        {
            double c = Math.Cos(2 * theta), s = Math.Sin(2 * theta);
            double e = WaveplateMuellerModel.Coherence(sigma), oneMinusE = WaveplateMuellerModel.OneMinusCoherence(sigma);
            var (n, length) = WaveplateMuellerModel.Axis(theta, delta, gamma);
            double cd = Math.Cos(length), sd = Math.Sin(length), half = Math.Sin(length / 2);
            var kn = WaveplateMuellerModel.Cross(n);
            double f1 = length > 0 ? (oneMinusE + 2 * e * half * half) / length : 0;
            double f2 = length > 0 ? e * sd / length : e;
            var dO = new double[3][,];
            for (int a = 0; a < 3; a++)
            {
                var t = new double[3];
                for (int i = 0; i < 3; i++) t[i] = (i == a ? 1 : 0) - n[a] * n[i];
                var kt = WaveplateMuellerModel.Cross(t);
                var m = new double[3, 3];
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                        m[i, j] = e * n[a] * (-sd * ((i == j ? 1 : 0) - n[i] * n[j]) + cd * kn[i, j])
                                  + f1 * (t[i] * n[j] + n[i] * t[j]) + f2 * kt[i, j];
                dO[a] = m;
            }
            var mTheta = new double[4, 4];
            var mDelta = new double[4, 4];
            var mGamma = new double[4, 4];
            var mSigma = new double[4, 4];
            double sigmaFactor = inCoherence ? 1 : -sigma * e;
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                {
                    mDelta[i + 1, j + 1] = c * dO[0][i, j] + s * dO[1][i, j];
                    mGamma[i + 1, j + 1] = dO[2][i, j];
                    mTheta[i + 1, j + 1] = 2 * delta * (-s * dO[0][i, j] + c * dO[1][i, j]);
                    mSigma[i + 1, j + 1] = sigmaFactor * (cd * ((i == j ? 1 : 0) - n[i] * n[j]) + sd * kn[i, j]);
                }
            return (mTheta, mDelta, mGamma, mSigma);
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

        /// <summary>The covariance of the parameters in <paramref name="free"/>, with each LED's e = exp(−σ²/2) in place of σ:
        /// (JᵀJ)⁻¹·SSR/(n − p), inverted with JᵀJ scaled to a unit diagonal (so a parameter that hardly matters doesn't spoil the
        /// others). One the data don't touch at all (a zero column) has infinite variance; null where it can't be had.</summary>
        public double[,]? Covariance(double[] p, int[] free)
        {
            var r = Residuals(p);
            var jac = Jacobian(p, free, inCoherence: true);
            int n = r.Length, k = free.Length;
            if (n <= k) return null;
            double s2 = Dot(r, r) / (n - k);
            var norm = new double[k];
            for (int a = 0; a < k; a++)
            {
                double sum = 0;
                for (int i = 0; i < n; i++) sum += jac[i, a] * jac[i, a];
                norm[a] = Math.Sqrt(sum);
            }
            var used = Enumerable.Range(0, k).Where(a => norm[a] > 0).ToArray();
            var cov = new double[k, k];
            foreach (int a in Enumerable.Range(0, k).Except(used)) cov[a, a] = double.PositiveInfinity;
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
            if (inv is null) return null;
            for (int a = 0; a < m; a++)
                for (int b = 0; b < m; b++)
                    cov[used[a], used[b]] = inv[a, b] / (norm[used[a]] * norm[used[b]]) * s2;
            return cov;
        }

        /// <summary>The data determine parameter <paramref name="index"/> (an axis) when it is fitted with the ones in
        /// <paramref name="free"/>: the standard error of its double (2θ, the model being in 2θ) at most <see cref="UndeterminedAngle"/>.</summary>
        public bool Determines(double[] p, int[] free, int index)
        {
            var cov = Covariance(p, free);
            int at = Array.IndexOf(free, index);
            return cov is not null && at >= 0 && 2 * Math.Sqrt(cov[at, at]) <= UndeterminedAngle;   // false for NaN too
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
