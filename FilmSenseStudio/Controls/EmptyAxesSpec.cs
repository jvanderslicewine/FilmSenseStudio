using FilmSenseStudio.Services;

namespace FilmSenseStudio.Controls;

/// <summary>
/// What an empty <see cref="ScatterPlot"/> draws instead of a "No Data" message: real axes, gridlines
/// and titles over a sensible default range for what the graph WILL show. Y labels use the same
/// channel vocabulary as the series' YAxisLabel ("Psi", "Delta", "N", "n", "R", ...). A tick of 0
/// means "pick a nice spacing".
/// </summary>
public sealed record EmptyAxesSpec(
    double XMin, double XMax, double XTick,
    string Y1Label, double Y1Min, double Y1Max, double Y1Tick,
    string? Y2Label = null, double Y2Min = 0, double Y2Max = 1)
{
    /// <summary>Default display range for a channel: Psi 0–90°, Delta over the canonical wrap
    /// [-90, 270), N/C/S −1…1, intensities 0…1, typical n / k / ε ranges.</summary>
    public static (double Min, double Max, double Tick) ChannelRange(string? label) => label switch
    {
        "Psi" => (0, 90, 15),
        "Delta" => (Data.DeltaConvention.Min, Data.DeltaConvention.Max, 90),
        "N" or "C" or "S" => (-1, 1, 0.5),
        "DOP" => (0, 1, 0.2),
        "R" or "T" or "Rp" or "Rs" or "Tp" or "Ts" or "|rp|" or "|rs|" or "|tp|" or "|ts|" => (0, 1, 0.2),
        "n" => (1, 3, 0.5),
        "k" => (0, 1, 0.2),
        "e1" => (0, 10, 2),
        "e2" => (0, 10, 2),
        _ => (0, 1, 0),
    };

    /// <summary>The FS spectral range (300–1000 nm) in the user's wavelength units, ascending.</summary>
    public static (double Min, double Max) WavelengthRange()
    {
        double a = UnitConverter.WavelengthToDisplay(300.0), b = UnitConverter.WavelengthToDisplay(1000.0);
        return a <= b ? (a, b) : (b, a);
    }

    /// <summary>Spectral graph (X = wavelength) of one channel, optionally with a second-axis channel.</summary>
    public static EmptyAxesSpec Spectral(string y1Label, string? y2Label = null)
    {
        var (xMin, xMax) = WavelengthRange();
        var (y1Min, y1Max, y1Tick) = ChannelRange(y1Label);
        var (y2Min, y2Max, _) = ChannelRange(y2Label);
        return new EmptyAxesSpec(xMin, xMax, 0, y1Label, y1Min, y1Max, y1Tick,
            y2Label, y2Min, y2Max);
    }

    /// <summary>Channel-vs-channel graph (e.g. a C-vs-N trajectory).</summary>
    public static EmptyAxesSpec ChannelVsChannel(string xLabel, string yLabel)
    {
        var (xMin, xMax, xTick) = ChannelRange(xLabel);
        var (yMin, yMax, yTick) = ChannelRange(yLabel);
        return new EmptyAxesSpec(xMin, xMax, xTick, yLabel, yMin, yMax, yTick);
    }

    /// <summary>Fallback when a graph declares nothing: wavelength X if its title says so, else 0…1.</summary>
    public static EmptyAxesSpec Generic(string? xTitle)
    {
        bool spectral = xTitle != null
            && (xTitle.StartsWith("Wavelength", System.StringComparison.OrdinalIgnoreCase)
                || xTitle.StartsWith("Photon energy", System.StringComparison.OrdinalIgnoreCase));
        var (xMin, xMax) = spectral ? WavelengthRange() : (0.0, 1.0);
        return new EmptyAxesSpec(xMin, xMax, 0, string.Empty, 0, 1, 0);
    }
}
