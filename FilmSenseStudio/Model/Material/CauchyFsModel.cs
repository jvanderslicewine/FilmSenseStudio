#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Film Sense re-parameterized Cauchy (n anchored at 633 nm) with the FS Urbach k tail. Mirrors
/// <see cref="CauchyModel"/> but exposes the FS coefficients (n633/nSlope/k633/kSlope) directly so
/// values transfer 1:1 from the Film Sense software. See <see cref="CauchyFsParameters"/> for the formulas.
/// </summary>
public sealed class CauchyFsModel : IMaterialModel
{
    // (1000/633)² — the constant subtracted so n(633 nm) == n633 exactly.
    private const double Inv633Sq = (1000.0 / 633.0) * (1000.0 / 633.0);

    [JsonProperty("Params")]
    public CauchyFsParameters Params { get; set; } = new CauchyFsParameters();

    [JsonConstructor]
    public CauchyFsModel([JsonProperty("Params")] CauchyFsParameters @params)
    {
        Params = @params ?? new CauchyFsParameters();
    }

    public CauchyFsModel() : this(new CauchyFsParameters()) { }

    public MaterialType MaterialType => MaterialType.CauchyFS;

    [JsonIgnore]
    public string DisplayName => "Cauchy FS";

    public bool HasEditableParameters => true;

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (wavelengths == null || wavelengths.Length == 0)
            throw new ArgumentException("wavelengths must be non-empty.");

        int W = wavelengths.Length;
        var n = new double[W];
        var k = new double[W];
        var Nc = new Complex[W];

        double n633 = Params.N633.Value;
        double nSlope = Params.Nslope.Value;
        double k633 = Params.K633.Value;
        double kSlope = Params.Kslope.Value;
        double cn = Params.Cn?.Value ?? 0.0;
        double dn = Params.Dn?.Value ?? 0.0;

        for (int i = 0; i < W; i++)
        {
            double lambdaNm = wavelengths[i];
            double inv = 1000.0 / lambdaNm;                 // = 1/λ(µm)
            double w2 = inv * inv;
            n[i] = n633 + nSlope * (w2 - Inv633Sq);
            // FS-1 Cauchy_X terms (FilmCalc LAYER::nk): + Cn·(w⁴ − w633⁴) + Dn·(1/w² − 1/w633²).
            if (cn != 0.0) n[i] += cn * (w2 * w2 - Inv633Sq * Inv633Sq);
            if (dn != 0.0) n[i] += dn * (1.0 / w2 - 1.0 / Inv633Sq);

            if (k633 == 0.0)
            {
                k[i] = 0.0;
            }
            else
            {
                // FS Urbach tail: k = k633·(λ/633)·exp(kSlope·(633/λ − 1)); k(633) == k633.
                double exponent = kSlope * (633.0 / lambdaNm - 1.0);
                exponent = Math.Max(-500.0, Math.Min(500.0, exponent));
                k[i] = k633 * (lambdaNm / 633.0) * Math.Exp(exponent);
            }

            Nc[i] = new Complex(n[i], -k[i]);
        }

        return (n, k, Nc);
    }
}
