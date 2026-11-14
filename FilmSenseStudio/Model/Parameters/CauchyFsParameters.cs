using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Film Sense re-parameterized Cauchy: n is anchored at 633 nm (the HeNe wavelength) so the constant
/// term IS the index there. n(λ) = n633 + nSlope·[(1000/λ)² − (1000/633)²] (λ in nm). The optional Urbach
/// tail gives k(λ) = k633·(λ/633)·exp(kSlope·(633/λ − 1)) so k = k633 at 633 nm.
/// Equivalent to the standard Cauchy with A = n633 − nSlope·(1000/633)², B = nSlope, C = 0.
/// The optional Cn and Dn terms make it the FS-1's Cauchy_X: + Cn·[w⁴ − w633⁴] + Dn·[1/w² − 1/w633²]
/// with w = 1000/λ (1/µm); both 0 by default (and then hidden in the layer editor).
/// </summary>
public sealed class CauchyFsParameters : BaseLayerParameters
{
    /// <summary>Index of refraction at 633 nm (the constant term).</summary>
    public Parameter N633 { get; set; } = new("n633", 1.45, false, 0.5, 5.0, 0);
    /// <summary>Dispersion slope (= standard Cauchy B, in µm²); &gt;0 is normal dispersion.</summary>
    public Parameter Nslope { get; set; } = new("nSlope", 0.01, false, -1.0, 1.0);
    /// <summary>Extinction coefficient k at 633 nm (0 ⇒ transparent / no Urbach tail).</summary>
    public Parameter K633 { get; set; } = new("k633", 0.0, false, 0, 10);
    /// <summary>Urbach tail steepness.</summary>
    public Parameter Kslope { get; set; } = new("kSlope", 2.0, false, 0, 100);
    /// <summary>FS-1 Cauchy_X λ⁻⁴ term (µm⁴), anchored at 633 nm; 0 = not used.</summary>
    public Parameter Cn { get; set; } = new("Cn", 0.0, false, -1.0, 1.0);
    /// <summary>FS-1 Cauchy_X λ² term (1/µm²), anchored at 633 nm (an IR absorption tail); 0 = not used.</summary>
    public Parameter Dn { get; set; } = new("Dn", 0.0, false, -1.0, 1.0);

    /// <summary>The layer IS a Cauchy_X (loaded from a CAUCHY_X file or model): Cn and Dn always show, even at 0.</summary>
    public bool CauchyX { get; set; }

    /// <summary>The Cauchy_X terms are in use (a Cauchy_X layer, or non-zero or fitted) — the layer editor shows them
    /// only then.</summary>
    [JsonIgnore]
    public bool UsesCauchyXTerms => CauchyX || Cn.Value != 0 || Dn.Value != 0 || Cn.Fit || Dn.Fit;

    [JsonIgnore]
    public override string DisplayName => "Cauchy FS: n(λ) = n633 + nSlope·[(1000/λ)² − (1000/633)²]";
}
