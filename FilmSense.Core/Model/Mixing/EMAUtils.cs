#nullable disable
using System;
using System.Linq;
using System.Numerics;

namespace FilmSenseStudio.Model;

/// <summary>
/// Effective-medium approximations on complex permittivities ε = N² (D. E. Aspnes, Thin Solid Films 89, 249 (1982);
/// D. A. G. Bruggeman, Ann. Phys. 416, 636 (1935); J. C. Maxwell Garnett (1904); H. Looyenga, Physica 31, 401 (1965)).
/// </summary>
public static class EMAUtils
{
    /// <summary>
    /// Bruggeman: Σ fᵢ(εᵢ − ε)/(εᵢ + κε) = 0 with screening κ = (1 − L)/L (L = 1/3: spheres), solved for ε by Newton's
    /// method from the volume average.
    /// </summary>
    public static Complex BruggemanEMA(Complex[] eps, double[] f, double L = 1.0 / 3.0, int maxIter = 100, double tol = 1e-12)
    {
        if (eps == null || f == null || eps.Length == 0 || eps.Length != f.Length)
            throw new ArgumentException("Permittivities and fractions must be non-empty and of equal length.");

        double screening = (1.0 - L) / L;
        Complex effective = VolumeAverage(eps, f);   // starting guess
        int iterations = 0;
        while (iterations++ < maxIter)
        {
            Complex residual = Complex.Zero, derivative = Complex.Zero;
            for (int i = 0; i < eps.Length; i++)
            {
                // constituent i's polarizability in the effective medium, and its ε-derivative
                Complex local = eps[i] + screening * effective;
                residual += f[i] * (eps[i] - effective) / local;
                derivative -= f[i] * ((1.0 + screening) * eps[i]) / (local * local);
            }

            Complex newton = residual / derivative;
            effective -= newton;
            if (Complex.Abs(newton) < tol) break;
        }
        return effective;
    }

    /// <summary>
    /// Maxwell Garnett with the largest-fraction component as host h: ε = ε_h(1 + 3S)/(1 − S),
    /// S = Σ fᵢ(εᵢ − ε_h)/(εᵢ + 2ε_h) over the inclusions (fractions normalized). Degenerate mixes fall back to Looyenga.
    /// </summary>
    public static Complex MaxwellGarnettEMA(Complex[] eps, double[] f)
    {
        ValidateInputs(eps, f);
        var share = Normalized(f);

        int host = 0;
        for (int i = 1; i < share.Length; i++)
            if (share[i] > share[host]) host = i;
        Complex eh = eps[host];

        Complex s = Complex.Zero;
        for (int i = 0; i < eps.Length; i++)
        {
            if (i == host || share[i] == 0) continue;
            Complex d = eps[i] + 2.0 * eh;
            if (!IsNearZero(d)) s += share[i] * (eps[i] - eh) / d;
        }

        Complex denom = 1.0 - s;
        return IsNearZero(denom) ? LooyengaEMA(eps, share) : eh * (1.0 + 3.0 * s) / denom;
    }

    /// <summary>Volume average ε = Σ fᵢεᵢ (fractions taken as given).</summary>
    public static Complex LinearEMA(Complex[] eps, double[] f)
    {
        ValidateInputs(eps, f);
        return VolumeAverage(eps, f);
    }

    /// <summary>Looyenga: ε^(1/3) = Σ fᵢ εᵢ^(1/3) (fractions normalized).</summary>
    public static Complex LooyengaEMA(Complex[] eps, double[] f)
    {
        ValidateInputs(eps, f);
        var share = Normalized(f);
        Complex root = Complex.Zero;
        for (int i = 0; i < eps.Length; i++)
            root += share[i] * Complex.Pow(eps[i], 1.0 / 3.0);
        return root * root * root;
    }

    private static Complex VolumeAverage(Complex[] eps, double[] f) =>
        eps.Zip(f).Aggregate(Complex.Zero, (sum, part) => sum + part.Second * part.First);

    private static double[] Normalized(double[] f)
    {
        double total = f.Sum();
        if (total <= 0) throw new ArgumentException("The fractions must add up to more than zero.");
        var share = new double[f.Length];
        for (int i = 0; i < f.Length; i++) share[i] = f[i] / total;
        return share;
    }

    private static void ValidateInputs(Complex[] eps, double[] f)
    {
        string problem = (eps, f) switch
        {
            (null, _) or (_, null) => null,
            ({ Length: 0 }, _) or (_, { Length: 0 }) => "No constituents to mix.",
            _ when eps.Length != f.Length => "Each constituent needs one fraction.",
            _ => null,
        };
        if (eps == null || f == null) throw new ArgumentNullException(eps == null ? nameof(eps) : nameof(f));
        if (problem != null) throw new ArgumentException(problem);
    }

    private static bool IsNearZero(Complex z) => Math.Abs(z.Real) + Math.Abs(z.Imaginary) < 1e-18;
}
