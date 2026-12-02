#nullable disable
using System;
using System.Linq;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Model.Elements;

/// <summary>An element model's Mueller matrices for the Mueller views: at the measurement's LEDs (each averaged over its band,
/// what the fit compares), or given ones on a wavelength grid (the smooth curve: what an LED centred at each wavelength would
/// read, <see cref="ElementFitter.Convolved"/>).</summary>
public sealed class ElementMuellerModel : IMuellerModel
{
    private readonly double[][,] _m;

    private ElementMuellerModel(double[] wavelengths, double[][,] matrices)
    {
        Wavelengths = wavelengths;
        _m = matrices;
    }

    public double[] Wavelengths { get; }

    public double Element(int k, int row, int col) => _m[k] is { } m ? m[row, col] : double.NaN;

    /// <summary>Given matrices (normalized) at given wavelengths: the LED-averaged model's (<see cref="ElementFitter.Convolved"/>).</summary>
    public static ElementMuellerModel FromMatrices(double[] wavelengths, double[][,] matrices) => new(wavelengths.ToArray(), matrices);

    /// <summary>The model at every LED of <paramref name="data"/>, band-averaged as the fit compares it.</summary>
    public static ElementMuellerModel AtLeds(ElementModel model, MuellerData data) =>
        new(data.Wavelengths.ToArray(), ElementFitter.LedMatrices(model, data));

    /// <summary>A wavelength grid for drawing the model's monochromatic functions between <paramref name="loNm"/> and
    /// <paramref name="hiNm"/> (the plots' "without LED bands" curve; the smooth curve with the LED bandwidth off): steps of at
    /// most 2 nm, and at least 12 points per period of its fastest variation.</summary>
    public static double[] SmoothGrid(ElementModel model, double loNm, double hiNm)
    {
        if (!(hiNm > loNm)) return new[] { loNm };
        var list = new System.Collections.Generic.List<double>();
        double x = loNm;
        while (x < hiNm && list.Count < 20000)
        {
            list.Add(x);
            double period = ElementFitter.FastestPeriod(model, x, forSearch: false);
            double step = Math.Min(2.0, double.IsFinite(period) ? period / 12 : 2.0);
            x += Math.Max(step, 0.02);
        }
        list.Add(hiNm);
        return list.ToArray();
    }
}
