namespace FilmSenseStudio.Services;

/// <summary>
/// Global multiplier for parameter mouse-wheel / arrow-key scroll steps. Set by the "Parameter
/// adjustment" slider in the Edit Parameter dialog and applied to the inline parameter scroll in
/// the Analysis panel, so EVERY modifier step (Shift, Ctrl+Shift, Alt+Shift) scales by the same
/// factor. Session-global (in memory); default 1 = no change.
/// </summary>
public static class ScrollSensitivity
{
    /// <summary>Slider positions (fine → coarse), symmetric about the middle (1.0).</summary>
    public static readonly double[] Steps = { 0.01, 0.1, 1.0, 10.0, 100.0 };

    /// <summary>Default slider index — the middle position, 1.0 (no scaling).</summary>
    public const int DefaultIndex = 2;

    /// <summary>Current multiplier applied on top of each control's base scroll step.</summary>
    public static double Multiplier { get; set; } = 1.0;
}
