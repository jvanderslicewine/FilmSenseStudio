namespace FilmSenseStudio.Data;

/// <summary>Tabulated n/k vs wavelength, used by the optical-properties plot.</summary>
public class RefractiveIndexData
{
    public double[] Wavelengths { get; set; }
    public double[] N { get; set; }
    public double[] K { get; set; }

    /// <summary>Extraordinary (Z) index for uniaxial layers; null for isotropic layers.</summary>
    public double[] NZ { get; set; }

    /// <summary>Extraordinary (Z) extinction coefficient for uniaxial layers; null for isotropic layers.</summary>
    public double[] KZ { get; set; }

    /// <summary>True when this layer is anisotropic and carries a separate extraordinary (Z) index.</summary>
    public bool IsUniaxial => NZ != null;

    /// <summary>A biaxial layer's y′ index, shown with the X (N, K) and Z values; null for any other layer.</summary>
    public double[] NY { get; set; }

    /// <summary>A biaxial layer's y′ extinction coefficient; null for any other layer.</summary>
    public double[] KY { get; set; }

    /// <summary>True when this layer is biaxial: N and K are its X values, with Y and Z beside them.</summary>
    public bool IsBiaxial => NY != null;

    /// <summary>Display label for the layer this index belongs to (e.g. layer name).</summary>
    public string LayerLabel { get; set; }

    /// <summary>Index-gradient n/k right at the top / bottom interfaces (linear scale or EMA
    /// void mix, whichever the layer uses); null when the layer has no gradient.</summary>
    public double[] GradientTopN { get; set; }
    public double[] GradientTopK { get; set; }
    public double[] GradientBottomN { get; set; }
    public double[] GradientBottomK { get; set; }

    /// <summary>True when the top/bottom gradient curves are available for display.</summary>
    public bool HasGradient => GradientTopN != null && GradientBottomN != null;

    /// <summary>The layer's n and k at the measurement's own wavelengths (the loaded data's, or the FS-8 LEDs' when
    /// no data is loaded), drawn as dots on the n/k plot; null when they could not be computed. For a uniaxial
    /// layer they are the arm the plot shows first (ordinary, or the one chosen).</summary>
    public double[] DataWavelengths { get; set; }
    public double[] DataN { get; set; }
    public double[] DataK { get; set; }

    /// <summary>True when the data-wavelength values are available.</summary>
    public bool HasDataPoints => DataWavelengths is { Length: > 0 } && DataN?.Length == DataWavelengths.Length
                                 && DataK?.Length == DataWavelengths.Length;

    public RefractiveIndexData(double[] wavelengths, double[] n, double[] k)
    {
        Wavelengths = wavelengths;
        N = n;
        K = k;
    }
}
