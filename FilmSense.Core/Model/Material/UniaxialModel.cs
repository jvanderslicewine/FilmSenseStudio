#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Uniaxial anisotropic material with optic axis perpendicular to the surface.
/// XY-plane (ordinary) sees MaterialXY; Z (extraordinary) sees MaterialZ.
/// </summary>
public sealed class UniaxialModel : IMaterialModel
{
    [JsonProperty]
    public IMaterialModel MaterialXY { get; set; }

    [JsonProperty]
    public IMaterialModel MaterialZ { get; set; }

    /// <summary>
    /// When true, the extraordinary (Z) index is the ordinary (XY) index plus a Cauchy-form offset
    /// (dA + dB/lambda^2 + dC/lambda^4); only one material (XY) is used and MaterialZ is ignored.
    /// </summary>
    [JsonProperty]
    public bool DifferenceMode { get; set; }

    /// <summary>Constant index offset (dA) applied to the extraordinary index in difference mode.</summary>
    [JsonProperty]
    public Parameter DiffA { get; set; } = new("dA", 0.0, false, -2.0, 2.0, 0.01);

    /// <summary>lambda^-2 index offset coefficient (dB) in difference mode.</summary>
    [JsonProperty]
    public Parameter DiffB { get; set; } = new("dB", 0.0, false, -0.5, 0.5, 0.001);

    /// <summary>lambda^-4 index offset coefficient (dC) in difference mode.</summary>
    [JsonProperty]
    public Parameter DiffC { get; set; } = new("dC", 0.0, false, -0.5, 0.5, 0.001);

    public MaterialType MaterialType => MaterialType.Uniaxial;

    [JsonIgnore]
    public string DisplayName => DifferenceMode
        ? $"Uniaxial diff ({MaterialXY?.DisplayName ?? "?"})"
        : $"Uniaxial ({MaterialXY?.DisplayName ?? "?"} / {MaterialZ?.DisplayName ?? "?"})";

    public bool HasEditableParameters => true;

    [JsonConstructor]
    public UniaxialModel(
        [JsonProperty("MaterialXY")] IMaterialModel materialXY = null,
        [JsonProperty("MaterialZ")] IMaterialModel materialZ = null)
    {
        MaterialXY = materialXY;
        MaterialZ = materialZ;
    }

    /// <summary>Ordinary (XY-plane) optical constants (isotropic path + s-polarization).</summary>
    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (MaterialXY == null)
            throw new InvalidOperationException("UniaxialModel: MaterialXY (ordinary) not defined.");
        return MaterialXY.CalculateOpticalConstants(wavelengths, ctx);
    }

    /// <summary>Extraordinary (Z) optical constants (p-polarization).</summary>
    public (double[] n, double[] k, Complex[] N) CalculateExtraordinaryOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (DifferenceMode)
        {
            // Z index = ordinary index + Cauchy-form offset; absorption (k) is unchanged.
            if (MaterialXY == null)
                throw new InvalidOperationException("UniaxialModel: MaterialXY not defined.");

            var (nXy, kXy, _) = MaterialXY.CalculateOpticalConstants(wavelengths, ctx);
            int len = wavelengths.Length;
            var n = new double[len];
            var k = new double[len];
            var N = new Complex[len];
            double dA = DiffA.Value, dB = DiffB.Value, dC = DiffC.Value;
            for (int i = 0; i < len; i++)
            {
                double um = wavelengths[i] / 1000.0;
                double um2 = um * um;
                double offset = dA + dB / um2 + dC / (um2 * um2);
                n[i] = nXy[i] + offset;
                k[i] = kXy[i];
                N[i] = new Complex(n[i], -k[i]);
            }

            return (n, k, N);
        }

        if (MaterialZ == null)
            throw new InvalidOperationException("UniaxialModel: MaterialZ (extraordinary) not defined.");
        return MaterialZ.CalculateOpticalConstants(wavelengths, ctx);
    }
}
