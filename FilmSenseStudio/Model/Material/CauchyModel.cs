#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Cauchy dispersion, n(λ) = A + B/λ² + C/λ⁴ (+ D·λ² for Cauchy_X), λ in µm, with an optional Urbach absorption
/// tail k(E) = kAmp·exp(Exp·(E − Eg)), E = 1.24/λ eV (kAmp = 0: transparent).
/// </summary>
public sealed class CauchyModel : IMaterialModel
{
    private const double MaxUrbachExponent = 500.0;   // keeps exp() finite far above the band edge

    [JsonConstructor]
    public CauchyModel([JsonProperty("Params")] CauchyParameters @params)
    {
        Params = @params ?? new CauchyParameters();
    }

    public CauchyModel() : this(new CauchyParameters()) { }

    // Member order is the JSON field order of saved models; keep it.
    [JsonProperty("Params")]
    public CauchyParameters Params { get; set; } = new CauchyParameters();

    public MaterialType MaterialType => MaterialType.Cauchy;

    [JsonIgnore]
    public string DisplayName => "Cauchy";

    public bool HasEditableParameters => true;

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (wavelengths == null || wavelengths.Length == 0)
            throw new ArgumentException("wavelengths must be non-empty.");

        var p = Params;
        double a = p.A.Value, b = p.B.Value, c = p.C.Value, d = p.D.Value;
        double amp = p.kAmp.Value, slope = p.Exp.Value, edge = p.Eg.Value;
        int count = wavelengths.Length;
        var n = new double[count];
        var k = new double[count];
        var N = new Complex[count];

        for (int i = 0; i < count; i++)
        {
            double um = wavelengths[i] / 1000.0;
            n[i] = a + b / (um * um) + c / Math.Pow(um, 4.0) + d * um * um;
            k[i] = amp == 0 ? 0 : amp * Math.Exp(Math.Clamp(slope * (1.24 / um - edge), -MaxUrbachExponent, MaxUrbachExponent));
            N[i] = new Complex(n[i], -k[i]);
        }

        return (n, k, N);
    }
}
