using System;
using Windows.UI;

namespace FilmSenseStudio.Analysis;

/// <summary>Maps a visible wavelength (nm) to an approximate RGB color for trajectory plots.</summary>
public static class PlotColors
{
    public static Color WavelengthToColor(double wl)
    {
        double r = 0, g = 0, b = 0;

        if (wl >= 380 && wl < 440) { r = -(wl - 440) / (440 - 380); b = 1; }
        else if (wl >= 440 && wl < 490) { g = (wl - 440) / (490 - 440); b = 1; }
        else if (wl >= 490 && wl < 510) { g = 1; b = -(wl - 510) / (510 - 490); }
        else if (wl >= 510 && wl < 580) { r = (wl - 510) / (580 - 510); g = 1; }
        else if (wl >= 580 && wl < 645) { r = 1; g = -(wl - 645) / (645 - 580); }
        else if (wl >= 645 && wl <= 780) { r = 1; }
        else if (wl < 380) { r = 0.4; b = 0.7; }       // UV - violet-ish
        else { r = 0.7; }                               // IR - deep red

        double factor = 1.0;
        if (wl >= 380 && wl < 420) factor = 0.3 + 0.7 * (wl - 380) / (420 - 380);
        else if (wl > 700 && wl <= 780) factor = 0.3 + 0.7 * (780 - wl) / (780 - 700);

        byte R = (byte)Math.Round(255 * Math.Clamp(r * factor, 0, 1));
        byte G = (byte)Math.Round(255 * Math.Clamp(g * factor, 0, 1));
        byte B = (byte)Math.Round(255 * Math.Clamp(b * factor, 0, 1));
        return Color.FromArgb(255, R, G, B);
    }
}
