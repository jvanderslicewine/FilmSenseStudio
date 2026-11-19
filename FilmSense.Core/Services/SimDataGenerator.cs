using System;
using System.Globalization;
using System.Text;

namespace FilmSenseStudio.Services;

/// <summary>
/// Synthesizes Film Sense data-file text for the simulator. Produces a physically plausible
/// single-film interference response (N/C/S vs wavelength) so the analysis pipeline has real
/// data to parse and fit without a connected instrument.
/// </summary>
internal static class SimDataGenerator
{
    // Representative FS-1 LED wavelength set (nm).
    private static readonly double[] Wavelengths =
    {
        385, 405, 425, 450, 470, 505, 530, 565, 590, 625, 660, 700, 740, 780, 810, 850,
    };

    public const double NominalAoi = 65.0;

    public static double[] LedWavelengths => Wavelengths;

    /// <summary>Builds a single-dataset Film_Sense_Data file for a given film thickness (nm).</summary>
    public static string BuildSingle(double thicknessNm, double nFilm = 1.46, double noise = 0.0)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Film_Sense_Data");
        sb.Append(Wavelengths.Length.ToString(CultureInfo.InvariantCulture))
          .Append('\t').Append(1)
          .Append('\t').Append(NominalAoi.ToString("0.0", CultureInfo.InvariantCulture))
          .AppendLine();

        AppendLineshapes(sb);
        AppendNcsBlock(sb, thicknessNm, nFilm, noise);
        return sb.ToString();
    }

    /// <summary>Builds a multi-dataset Film_Sense_Dyn_Data file for a series of thicknesses.</summary>
    public static string BuildDynamic(double[] thicknesses, double nFilm = 1.46, double noise = 0.0)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Film_Sense_Dyn_Data");
        sb.Append(Wavelengths.Length.ToString(CultureInfo.InvariantCulture))
          .Append('\t').Append(thicknesses.Length)
          .Append('\t').Append(NominalAoi.ToString("0.0", CultureInfo.InvariantCulture))
          .AppendLine();

        AppendLineshapes(sb);
        foreach (var t in thicknesses)
            AppendNcsBlock(sb, t, nFilm, noise);

        return sb.ToString();
    }

    private static void AppendLineshapes(StringBuilder sb)
    {
        foreach (var wl in Wavelengths)
        {
            // wavelength  W  E_L  E_R  E_L2  E_R2  S
            sb.Append(wl.ToString("0.000", CultureInfo.InvariantCulture)).Append('\t')
              .Append("12.0").Append('\t')
              .Append("6.0").Append('\t')
              .Append("6.0").Append('\t')
              .Append("1.0").Append('\t')
              .Append("1.0").Append('\t')
              .Append("1.0").AppendLine();
        }
    }

    private static void AppendNcsBlock(StringBuilder sb, double thicknessNm, double nFilm, double noise)
    {
        var rng = noise > 0 ? new Random() : null;
        double aoiRad = NominalAoi * Math.PI / 180.0;
        double sinFilm = Math.Sin(aoiRad) / nFilm;
        double cosFilm = Math.Sqrt(Math.Max(0.0, 1.0 - sinFilm * sinFilm));

        foreach (var wl in Wavelengths)
        {
            // Interference phase through the film (round trip).
            double phase = 4.0 * Math.PI * nFilm * thicknessNm * cosFilm / wl;

            // Toy Psi/Delta response with thickness-dependent oscillation.
            double psiDeg = 18.0 + 8.0 * (0.5 + 0.5 * Math.Cos(phase)) + 4.0 * (wl - 600.0) / 600.0;
            psiDeg = Math.Clamp(psiDeg, 1.0, 44.0);
            double deltaDeg = 90.0 + 80.0 * Math.Sin(phase);

            double psi = psiDeg * Math.PI / 180.0;
            double delta = deltaDeg * Math.PI / 180.0;

            double n = Math.Cos(2.0 * psi);
            double c = Math.Sin(2.0 * psi) * Math.Cos(delta);
            double s = Math.Sin(2.0 * psi) * Math.Sin(delta);
            double degPol = 0.999;

            if (rng is not null)
            {
                n += (rng.NextDouble() - 0.5) * noise;
                c += (rng.NextDouble() - 0.5) * noise;
                s += (rng.NextDouble() - 0.5) * noise;
            }

            sb.Append(n.ToString("0.000000", CultureInfo.InvariantCulture)).Append('\t')
              .Append(c.ToString("0.000000", CultureInfo.InvariantCulture)).Append('\t')
              .Append(s.ToString("0.000000", CultureInfo.InvariantCulture)).Append('\t')
              .Append(degPol.ToString("0.000000", CultureInfo.InvariantCulture)).AppendLine();
        }
    }
}
