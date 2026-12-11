#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Anisotropic material (the class keeps its first name, the one saved models store it under).
/// <para>
/// Uniaxial by default: fields normal to the optic axis see MaterialXY (ordinary), fields along it MaterialZ
/// (extraordinary). <see cref="Biaxial"/> adds a third index, MaterialY, so the principal axes x′, y′, z′ see
/// MaterialXY, MaterialY and MaterialZ (orthorhombic: the three axes are perpendicular at every wavelength).
/// </para>
/// <para>
/// With all three Euler angles at 0 the principal axes lie along the sample's axes: x along the surface in the plane
/// of incidence (pointing the way the beam travels), z along the surface normal into the sample, y completing the
/// right-handed set. So the default uniaxial material has its optic axis along the surface normal. The angles turn
/// the axes as R = Rz(Phi)·Rx(Theta)·Rz(Psi) (z-x-z): Theta tilts the z′ axis away from the normal, Phi turns the
/// tilted material about the normal, Psi turns it about its own z′ axis (no effect on a uniaxial material).
/// </para>
/// <para>
/// A uniaxial material with its axis along the normal keeps p and s light separate and is computed by the 2×2 model;
/// any other orientation, and every biaxial material, needs the 4×4 model (<see cref="NeedsFullMatrix"/>).
/// </para>
/// </summary>
public sealed class UniaxialModel : IMaterialModel
{
    [JsonProperty]
    public IMaterialModel MaterialXY { get; set; }

    [JsonProperty]
    public IMaterialModel MaterialZ { get; set; }

    /// <summary>Biaxial: the y′ axis has its own index (<see cref="MaterialY"/>, or the y′ offset in difference mode)
    /// instead of sharing MaterialXY with x′.</summary>
    [JsonProperty]
    public bool Biaxial { get; set; }

    /// <summary>The y′ index of a biaxial material (not used in difference mode). Null reads as MaterialXY.</summary>
    [JsonProperty]
    public IMaterialModel MaterialY { get; set; }

    /// <summary>
    /// When true, the extraordinary (Z) index is the ordinary (XY) index plus a Cauchy-form offset
    /// (dA + dB/lambda^2 + dC/lambda^4); only one material (XY) is used and MaterialZ is ignored. A biaxial
    /// material's y′ index is the XY index plus its own offset (dAy, dBy, dCy) the same way.
    /// </summary>
    [JsonProperty]
    public bool DifferenceMode { get; set; }

    /// <summary>Constant index offset (dA) applied to the extraordinary index in difference mode. Like dB and dC it
    /// has no start-value search by default (Increment 0): searched together, their grids multiply with each other
    /// and with a thickness search into millions of starting points.</summary>
    [JsonProperty]
    public Parameter DiffA { get; set; } = new("dA", 0.0, false, -2.0, 2.0);

    /// <summary>lambda^-2 index offset coefficient (dB) in difference mode.</summary>
    [JsonProperty]
    public Parameter DiffB { get; set; } = new("dB", 0.0, false, -0.5, 0.5);

    /// <summary>lambda^-4 index offset coefficient (dC) in difference mode.</summary>
    [JsonProperty]
    public Parameter DiffC { get; set; } = new("dC", 0.0, false, -0.5, 0.5);

    /// <summary>Constant index offset of the y′ index (biaxial, difference mode).</summary>
    [JsonProperty]
    public Parameter DiffYA { get; set; } = new("dAy", 0.0, false, -2.0, 2.0);

    /// <summary>lambda^-2 offset coefficient of the y′ index (biaxial, difference mode).</summary>
    [JsonProperty]
    public Parameter DiffYB { get; set; } = new("dBy", 0.0, false, -0.5, 0.5);

    /// <summary>lambda^-4 offset coefficient of the y′ index (biaxial, difference mode).</summary>
    [JsonProperty]
    public Parameter DiffYC { get; set; } = new("dCy", 0.0, false, -0.5, 0.5);

    /// <summary>Euler angle Phi (deg): turns the material about the surface normal.</summary>
    [JsonProperty]
    public Parameter Phi { get; set; } = new("Phi", 0.0, false, -360.0, 360.0, 0, "°");

    /// <summary>Euler angle Theta (deg): tilts the z′ axis (a uniaxial material's optic axis) away from the surface
    /// normal.</summary>
    [JsonProperty]
    public Parameter Theta { get; set; } = new("Theta", 0.0, false, -180.0, 180.0, 0, "°");

    /// <summary>Euler angle Psi (deg): turns the material about its own z′ axis (no effect when uniaxial).</summary>
    [JsonProperty]
    public Parameter Psi { get; set; } = new("Psi", 0.0, false, -360.0, 360.0, 0, "°");

    public MaterialType MaterialType => MaterialType.Uniaxial;

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            string xy = MaterialXY?.DisplayName ?? "?";
            if (Biaxial)
                return DifferenceMode ? $"Biaxial diff ({xy})" : $"Biaxial ({xy} / {(MaterialY ?? MaterialXY)?.DisplayName ?? "?"} / {MaterialZ?.DisplayName ?? "?"})";
            return DifferenceMode ? $"Uniaxial diff ({xy})" : $"Uniaxial ({xy} / {MaterialZ?.DisplayName ?? "?"})";
        }
    }

    public bool HasEditableParameters => true;

    /// <summary>The z′ axis is along the surface normal (Theta is 0 or ±180°).</summary>
    [JsonIgnore]
    public bool AxisIsNormal => Math.Abs(Math.Sin((Theta?.Value ?? 0.0) * Math.PI / 180.0)) < 1e-9;

    /// <summary>The material converts p and s light into each other, or shows them different in-plane indices: it
    /// needs the 4×4 model. False for a uniaxial material with its optic axis along the surface normal.</summary>
    [JsonIgnore]
    public bool NeedsFullMatrix => Biaxial || !AxisIsNormal;

    [JsonConstructor]
    public UniaxialModel(
        [JsonProperty("MaterialXY")] IMaterialModel materialXY = null,
        [JsonProperty("MaterialZ")] IMaterialModel materialZ = null)
    {
        MaterialXY = materialXY;
        MaterialZ = materialZ;
    }

    /// <summary>Ordinary (XY-plane) optical constants (isotropic path + s-polarization); a biaxial material's x′ index.</summary>
    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (MaterialXY == null)
            throw new InvalidOperationException("UniaxialModel: MaterialXY (ordinary) not defined.");
        return MaterialXY.CalculateOpticalConstants(wavelengths, ctx);
    }

    /// <summary>Extraordinary (Z) optical constants (p-polarization); a biaxial material's z′ index.</summary>
    public (double[] n, double[] k, Complex[] N) CalculateExtraordinaryOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (DifferenceMode) return OffsetFromXY(wavelengths, ctx, DiffA.Value, DiffB.Value, DiffC.Value);

        if (MaterialZ == null)
            throw new InvalidOperationException("UniaxialModel: MaterialZ (extraordinary) not defined.");
        return MaterialZ.CalculateOpticalConstants(wavelengths, ctx);
    }

    /// <summary>A biaxial material's y′ optical constants (the ordinary ones when it is uniaxial).</summary>
    public (double[] n, double[] k, Complex[] N) CalculateYOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (!Biaxial) return CalculateOpticalConstants(wavelengths, ctx);
        if (DifferenceMode) return OffsetFromXY(wavelengths, ctx, DiffYA.Value, DiffYB.Value, DiffYC.Value);
        return (MaterialY ?? MaterialXY ?? throw new InvalidOperationException("UniaxialModel: MaterialXY not defined."))
            .CalculateOpticalConstants(wavelengths, ctx);
    }

    /// <summary>The XY index plus a Cauchy-form offset dA + dB/λ² + dC/λ⁴ (λ in µm); absorption (k) unchanged.</summary>
    private (double[] n, double[] k, Complex[] N) OffsetFromXY(double[] wavelengths, IOpticalContext ctx, double dA, double dB, double dC)
    {
        if (MaterialXY == null)
            throw new InvalidOperationException("UniaxialModel: MaterialXY not defined.");

        var (nXy, kXy, _) = MaterialXY.CalculateOpticalConstants(wavelengths, ctx);
        int len = wavelengths.Length;
        var n = new double[len];
        var k = new double[len];
        var N = new Complex[len];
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

    /// <summary>The rotation R = Rz(Phi)·Rx(Theta)·Rz(Psi) (3×3, row-major) that takes the principal axes to the
    /// sample's: the tensor in the sample frame is R·diag(εx′, εy′, εz′)·Rᵀ, and R's columns are x′, y′, z′.</summary>
    public void FillRotation(double[] r)
    {
        const double ToRad = Math.PI / 180.0;
        (double sf, double cf) = Math.SinCos((Phi?.Value ?? 0.0) * ToRad);
        (double st, double ct) = Math.SinCos((Theta?.Value ?? 0.0) * ToRad);
        (double sp, double cp) = Math.SinCos((Psi?.Value ?? 0.0) * ToRad);
        r[0] = cf * cp - sf * ct * sp; r[1] = -cf * sp - sf * ct * cp; r[2] = sf * st;
        r[3] = sf * cp + cf * ct * sp; r[4] = -sf * sp + cf * ct * cp; r[5] = -cf * st;
        r[6] = st * sp; r[7] = st * cp; r[8] = ct;
    }
}
