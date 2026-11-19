#nullable disable
using System;

namespace FilmSenseStudio.Model.Oscillators;

/// <summary>
/// Gaussian absorption band, odd in E so ε stays Kramers-Kronig consistent (D. De Sousa Meneses, M. Malki and
/// P. Echegut, J. Non-Cryst. Solids 352, 769 (2006)):
/// ε₂ = A·[exp(−((E − En)/σ)²) − exp(−((E + En)/σ)²)],
/// ε₁ = −(2A/√π)·[F((E − En)/σ) − F((E + En)/σ)], F = Dawson's integral, σ = Br / (2√ln2) (Br is the FWHM).
/// </summary>
public sealed class GaussianOscillator : OscillatorBase
{
    private static readonly double FwhmPerSigma = 2.0 * Math.Sqrt(Math.Log(2.0));

    public GaussianOscillator() { }

    public GaussianOscillator(double amp, double br, double en, bool enabled = false)
    {
        Amp.Value = amp;
        Br.Value = br;
        En.Value = en;
        Amp.Fit = Br.Fit = En.Fit = false;
        Enabled = enabled;
    }

    public override OscillatorType Type => OscillatorType.Gaussian;

    [Param] public Parameter Amp { get; private set; } = new("Amp", 1.0, false, 0.0, 1e4);
    [Param] public Parameter Br { get; private set; } = new("Br", 0.5, false, 1e-4, 5.0, unit: "eV");
    [Param] public Parameter En { get; private set; } = new("En", 4.0, false, 0.0, 15.0, unit: "eV");

    public override (double de1, double de2) EvaluateEpsilon(double E)
    {
        var (z, mirror) = ReducedEnergies(E, En.Value, Br.Value);
        double amp = Amp.Value;
        return (-amp * (2.0 / Math.Sqrt(Math.PI)) * (DawsonIntegral.F(z) - DawsonIntegral.F(mirror)), Lobes(amp, z, mirror));
    }

    /// <summary>ε₂ of a Gaussian band (amplitude, center, FWHM) at <paramref name="E"/>.</summary>
    internal static double Absorption(double E, double amp, double center, double fwhm)
    {
        var (z, mirror) = ReducedEnergies(E, center, fwhm);
        return Lobes(amp, z, mirror);
    }

    // (E − En)/σ for the band and (E + En)/σ for its mirror image at −En
    private static (double Z, double Mirror) ReducedEnergies(double E, double center, double fwhm)
    {
        double sigma = Math.Max(fwhm, 1e-12) / FwhmPerSigma;
        return ((E - center) / sigma, (E + center) / sigma);
    }

    private static double Lobes(double amp, double z, double mirror) => amp * (Math.Exp(-z * z) - Math.Exp(-mirror * mirror));

    public override OscillatorBase Clone() => this.DeepClone<GaussianOscillator>();

    /// <summary>
    /// Dawson's integral F(x) = exp(−x²)∫₀ˣ exp(t²)dt. For |x| ≤ 10 it is tabulated by classical fourth-order
    /// Runge-Kutta on F′ = 1 − 2xF, F(0) = 0, in steps of 0.001 and interpolated linearly; beyond that the asymptotic
    /// series F ≈ 1/(2x) + 1/(4x³) + 3/(8x⁵) + 15/(16x⁷) (Abramowitz &amp; Stegun 7.1.23). F is odd.
    /// </summary>
    private static class DawsonIntegral
    {
        private const double Step = 0.001;
        private const double TableEnd = 10.0;
        private static readonly double[] Table = Integrate();

        public static double F(double x)
        {
            double r = Math.Abs(x);
            if (r < 1e-12) return 0.0;
            double f = r <= TableEnd ? Interpolate(r) : Asymptotic(r);
            return x < 0 ? -f : f;
        }

        private static double Interpolate(double r)
        {
            double pos = r / Step;
            int j = Math.Min((int)pos, Table.Length - 2);
            double t = pos - j;
            return Table[j] + t * (Table[j + 1] - Table[j]);
        }

        private static double Asymptotic(double r)
        {
            double u = 1.0 / r;
            double u2 = u * u;
            return 0.5 * u
                 + 0.25 * u * u2
                 + 0.375 * u * u2 * u2
                 + 0.9375 * u * u2 * u2 * u2;
        }

        private static double[] Integrate()
        {
            static double Slope(double x, double f) => 1.0 - 2.0 * x * f;

            var table = new double[(int)(TableEnd / Step) + 1];
            double h = Step, x = 0.0, f = 0.0;
            for (int j = 1; j < table.Length; j++)
            {
                double mid = x + 0.5 * h;
                double s1 = Slope(x, f);
                double s2 = Slope(mid, f + 0.5 * h * s1);
                double s3 = Slope(mid, f + 0.5 * h * s2);
                double s4 = Slope(x + h, f + h * s3);
                f += (h / 6.0) * (s1 + 2.0 * s2 + 2.0 * s3 + s4);
                x += h;
                table[j] = f;
            }
            return table;
        }
    }
}
