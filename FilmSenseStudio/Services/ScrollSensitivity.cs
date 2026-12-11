using System;

namespace FilmSenseStudio.Services;

/// <summary>
/// The positions of the "Parameter adjustment" slider in the Edit Parameter dialog. The slider sets the parameter's own
/// <see cref="FilmSenseStudio.Model.Parameter.Adjustment"/>: a multiplier on that parameter's wheel / arrow-key step,
/// so every modifier step (Shift, Ctrl+Shift, Alt+Shift) of that one parameter scales by it. Default 1 = no change.
/// </summary>
public static class ScrollSensitivity
{
    /// <summary>Slider positions (fine → coarse), symmetric about the middle (1.0).</summary>
    public static readonly double[] Steps = { 0.01, 0.1, 1.0, 10.0, 100.0 };

    /// <summary>Default slider index — the middle position, 1.0 (no scaling).</summary>
    public const int DefaultIndex = 2;

    /// <summary>The slider position that shows a multiplier: the nearest of <see cref="Steps"/> (as a ratio).</summary>
    public static int IndexOf(double multiplier)
    {
        if (!(multiplier > 0) || !double.IsFinite(multiplier)) return DefaultIndex;
        int best = DefaultIndex;
        for (int i = 0; i < Steps.Length; i++)
            if (Math.Abs(Math.Log(multiplier / Steps[i])) < Math.Abs(Math.Log(multiplier / Steps[best]))) best = i;
        return best;
    }
}
