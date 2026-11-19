#nullable disable
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Data;

/// <summary>
/// Factory-measured Film Sense LED lineshape table (peak wavelength, FWHM, tail decay constants,
/// Gaussian/exponential mix, symmetry), shared by data simulation and the Factory Setup
/// wavelength-calibration tool. FS-8 uses all eight LEDs; FS-4 uses the four mid-spectrum LEDs
/// (450.78 / 519.63 / 593.75 / 656.19 nm).
/// </summary>
public static class FsLedDefaults
{
    public static readonly LedLineshape[] Fs8Table =
    {
        new() { P = 368.64, W = 16.63, E_L = 3.53, E_R = 6.68, E_L2 = 1.290, E_R2 = 1.253, S = 0.290 },
        new() { P = 450.78, W = 13.62, E_L = 2.63, E_R = 9.48, E_L2 = 1.090, E_R2 = 1.356, S = 0.145 },
        new() { P = 519.63, W = 24.18, E_L = 2.33, E_R = 7.36, E_L2 = 1.129, E_R2 = 1.594, S = 0.297 },
        new() { P = 593.75, W = 14.10, E_L = 5.66, E_R = 4.50, E_L2 = 1.250, E_R2 = 1.046, S = -0.121 },
        new() { P = 656.19, W = 16.52, E_L = 4.74, E_R = 4.50, E_L2 = 1.152, E_R2 = 0.978, S = -0.166 },
        new() { P = 732.33, W = 24.48, E_L = 4.54, E_R = 3.50, E_L2 = 1.071, E_R2 = 1.006, S = -0.088 },
        new() { P = 851.09, W = 23.52, E_L = 5.83, E_R = 3.70, E_L2 = 1.070, E_R2 = 0.900, S = -0.314 },
        new() { P = 944.59, W = 24.97, E_L = 3.40, E_R = 3.56, E_L2 = 0.650, E_R2 = 0.731, S = -0.191 },
    };

    /// <summary>Indices into <see cref="Fs8Table"/> for the FS-4 instrument's LEDs.</summary>
    public static readonly int[] Fs4Indices = { 1, 2, 3, 4 };

    /// <summary>
    /// The LED set for an instrument, DEEP-CLONED (callers can never mutate the shared table),
    /// ordered by ascending peak wavelength — i.e. UV first, matching the calibration walk order.
    /// </summary>
    public static List<LedLineshape> LedsFor(bool isFs8)
    {
        var source = isFs8 ? Fs8Table : Fs4Indices.Select(i => Fs8Table[i]);
        return source.Select(Clone).OrderBy(ls => ls.P).ToList();
    }

    public static LedLineshape Clone(LedLineshape ls) => new()
    {
        P = ls.P,
        W = ls.W,
        E_L = ls.E_L,
        E_R = ls.E_R,
        E_L2 = ls.E_L2,
        E_R2 = ls.E_R2,
        S = ls.S,
    };
}
