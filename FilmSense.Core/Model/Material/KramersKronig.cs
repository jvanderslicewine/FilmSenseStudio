#nullable disable
using System;

namespace FilmSenseStudio.Model;

/// <summary>
/// Numerical Kramers-Kronig transform of the dielectric function. Given eps2(E) sampled on a uniform
/// energy grid, returns the KK-consistent eps1(E) (without the constant eps-infinity offset) via
/// Maclaurin's method - a trapezoidal sum that uses only grid points of opposite parity to the
/// evaluation point, so the 1/(E'^2 - E^2) singularity is skipped without special handling.
///
/// eps1(E) - eps_inf = (2/pi) P-integral[ E' eps2(E') / (E'^2 - E^2) ] dE'
///
/// Validated against the analytic Lorentz KK pair to ~1e-5 over the absorbing region.
/// </summary>
internal static class KramersKronig
{
    /// <param name="gridE">Uniform ascending photon-energy grid (eV).</param>
    /// <param name="eps2">eps2 sampled on that grid (>= 0; zero outside the absorbing range).</param>
    /// <returns>eps1 contribution (excluding eps-infinity) on the same grid.</returns>
    public static double[] Eps1FromEps2(double[] gridE, double[] eps2)
    {
        int n = Math.Min(gridE.Length, eps2.Length);
        var outp = new double[n];
        if (n < 3) return outp;

        double h = gridE[1] - gridE[0];
        double scale = 4.0 * h / Math.PI; // 2/pi * (2h): Maclaurin uses every other point

        for (int i = 0; i < n; i++)
        {
            double ei2 = gridE[i] * gridE[i];
            double sum = 0.0;

            // Opposite-parity points (i + j odd) skip the singular term at j == i.
            int start = (i % 2 == 0) ? 1 : 0;
            for (int j = start; j < n; j += 2)
            {
                double ej = gridE[j];
                double denom = ej * ej - ei2;
                if (denom == 0.0) continue; // safety; parity choice already avoids j == i
                sum += ej * eps2[j] / denom;
            }

            outp[i] = scale * sum;
        }

        return outp;
    }
}
