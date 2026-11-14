using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>Parameters of <see cref="CauchyModel"/>. Declaration order is the editor's row order and the JSON field
/// order; keep it.</summary>
public sealed class CauchyParameters : BaseLayerParameters
{
    public Parameter A { get; set; } = new("A", value: 1.45, fit: false, min: 0.5, max: 5.0, increment: 0);
    public Parameter B { get; set; } = new("B", value: 0.01, fit: false, min: -0.05, max: 0.1);
    public Parameter C { get; set; } = new("C", value: 0.0, fit: false, min: 0, max: 0.05);

    // Urbach tail: amplitude, decay rate (1/eV) and band-edge energy (eV)
    public Parameter kAmp { get; set; } = new("kAmp", value: 0.000, fit: false, min: 0, max: 10);
    public Parameter Exp { get; set; } = new("Exp", value: 1.50, fit: false, min: 0.01, max: 50);
    public Parameter Eg { get; set; } = new("Eg", value: 3.5, fit: false, min: 0.5, max: 10);

    /// <summary>Cauchy_X infrared term + D·λ² (λ in µm, D in 1/µm²); 0 when unused.</summary>
    public Parameter D { get; set; } = new("D", value: 0.0, fit: false, min: -0.1, max: 0.1);

    /// <summary>The layer is a Cauchy_X (A, B, C, D): the editor shows D even at 0.</summary>
    public bool CauchyX { get; set; }

    /// <summary>D takes part (a Cauchy_X layer, or D non-zero or fitted); the editor shows it only then.</summary>
    [JsonIgnore]
    public bool UsesD => CauchyX || D.Value != 0 || D.Fit;

    [JsonIgnore]
    public override string DisplayName => UsesD
        ? "Cauchy_X: n(lambda) = A + B/lambda^2 + C/lambda^4 + D*lambda^2"
        : "Cauchy: n(lambda) = A + B/lambda^2 + C/lambda^4";
}
