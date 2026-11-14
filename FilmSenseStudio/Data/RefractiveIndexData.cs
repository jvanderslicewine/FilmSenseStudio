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

    /// <summary>True when this layer is uniaxial and carries a separate extraordinary (Z) index.</summary>
    public bool IsUniaxial => NZ != null;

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

    public RefractiveIndexData(double[] wavelengths, double[] n, double[] k)
    {
        Wavelengths = wavelengths;
        N = n;
        K = k;
    }
}
