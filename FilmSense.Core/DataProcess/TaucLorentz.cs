#nullable disable
using System;
using System.Numerics;

namespace FilmSenseStudio;

/// <summary>
/// Tauc-Lorentz dielectric function, G. E. Jellison Jr. and F. A. Modine, Appl. Phys. Lett. 69, 371 (1996) and the
/// erratum Appl. Phys. Lett. 69, 2137 (1996). Parameters: amplitude A, resonance E0, broadening C, Tauc gap Eg (eV).
/// ε₂ is zero up to Eg exactly (no clamping of Eg against E0); ε₁ is the paper's closed-form Kramers-Kronig integral,
/// evaluated with complex α and γ so it continues analytically past critical damping (C &gt; 2·E0).
/// </summary>
public static class TaucLorentzModel
{
    /// <summary>ε₂(E) = A·E0·C·(E − Eg)² / [(E² − E0²)² + C²E²] / E for E &gt; Eg, else 0.</summary>
    public static double CalculateEps2(double E, double Eg, double E0, double C, double A)
    {
        if (!(E > Eg)) return 0.0;
        double numerator = A * E0 * C * Math.Pow(E - Eg, 2);
        double resonance = Math.Pow(E * E - E0 * E0, 2) + Math.Pow(C * E, 2);
        return numerator / resonance * (1.0 / E);
    }

    /// <summary>
    /// ε₁(E): <paramref name="Einf"/> + the Tauc-Lorentz Kramers-Kronig term + a UV pole (amplitude
    /// <paramref name="UVamp"/> at <paramref name="UVEn"/>) + an IR pole (amplitude <paramref name="IRamp"/> at 1 meV).
    /// </summary>
    public static double CalculateEps1(double E, double Eg, double E0, double C, double A,
        double Einf, double UVamp, double UVEn, double IRamp)
    {
        var tl = new Integral(E, Eg, E0, C, A);
        return (Einf + tl.Value() + SellmeierPole(UVamp, UVEn, E) + SellmeierPole(IRamp, 0.001, E)).Real;
    }

    private static double SellmeierPole(double amp, double at, double E) => amp / (at * at - E * E);

    /// <summary>
    /// The closed-form ε₁ integral (their eq. 3) at one photon energy, organized around the invariants it shares:
    /// α = √(4E0² − C²), γ² = E0² − C²/2, ζ⁴ = (E² − γ²)² + α²C²/4 and the coefficients a_ln, a_atan.
    /// </summary>
    private readonly struct Integral
    {
        private readonly double e, eg, e0, c, amp;
        private readonly double eSq, egSq, e0Sq, gapWeight;   // E², Eg², E0², Eg²C²
        private readonly Complex alpha, gammaSq, piZeta;       // α, γ², π·ζ⁴

        public Integral(double E, double Eg, double E0, double C, double A)
        {
            // α divides below and vanishes at critical damping (C = 2E0): step just off that single point
            const double offCritical = 1e-6;
            if (Math.Abs(C - 2 * E0) < offCritical) C = 2 * E0 - offCritical;

            (e, eg, e0, c, amp) = (E, Eg, E0, C, A);
            eSq = E * E;
            egSq = Eg * Eg;
            e0Sq = E0 * E0;
            gapWeight = egSq * C * C;
            alpha = Complex.Sqrt(4 * E0 * E0 - C * C);
            Complex gamma = Complex.Sqrt(e0Sq - C * C / 2);
            gammaSq = gamma * gamma;
            Complex zeta4 = Complex.Pow(eSq - gammaSq, 2) + alpha * alpha * C * C / 4;
            piZeta = Math.PI * zeta4;
        }

        public Complex Value() => LogPrefactor * LogTerm - ArctanTerm + GammaTerm - EdgeTerm + GapTerm;

        private double ALn => (egSq - e0Sq) * e * e + gapWeight - e0Sq * (e0Sq + 3 * eg * eg);
        private double AAtan => (eSq - e0Sq) * (e0Sq + egSq) + gapWeight;

        private Complex LogPrefactor => amp * c / piZeta;

        private Complex LogTerm
        {
            get
            {
                double sum = e0Sq + egSq;
                return ALn / (2 * alpha * e0) * Complex.Log((sum + alpha * eg) / (sum - alpha * eg));
            }
        }

        private Complex ArctanTerm =>
            amp / piZeta * (AAtan / e0) * (Math.PI - Arctan((2 * eg + alpha) / c) + Arctan((-2 * eg + alpha) / c));

        private Complex GammaTerm =>
            2 * amp * e0 / (piZeta * alpha) * eg * (eSq - gammaSq) * (Math.PI + 2 * Arctan(2 * (gammaSq - egSq) / (alpha * c)));

        private Complex EdgeTerm =>
            amp * e0 * c / piZeta * ((eSq + egSq) / e) * LogOfMagnitude(Math.Abs(e - eg) / (e + eg));

        private Complex GapTerm =>
            2 * amp * e0 * c / piZeta * eg * LogOfMagnitude(Math.Abs(e - eg) * (e + eg) / Math.Sqrt(Math.Pow(e0Sq - egSq, 2) + gapWeight));
    }

    /// <summary>ln|x|, nudged by 1e-9 so the logarithmic singularity at E = Eg stays finite.</summary>
    private static double LogOfMagnitude(double x) => Math.Log(Math.Abs(x + 1e-9));

    /// <summary>Complex arctangent from its logarithmic form, (i/2)·[ln(1 − iz) − ln(1 + iz)].</summary>
    private static Complex Arctan(Complex z)
    {
        Complex halfI = 0.5 * Complex.ImaginaryOne;
        return halfI * (Complex.Log(1 - Complex.ImaginaryOne * z) - Complex.Log(1 + Complex.ImaginaryOne * z));
    }
}
