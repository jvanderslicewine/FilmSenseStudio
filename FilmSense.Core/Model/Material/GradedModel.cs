#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>How a graded layer's index varies with depth.</summary>
public enum GradeType
{
    /// <summary>The complex index is scaled linearly with depth, symmetric about the host
    /// (depth-averaged) index: +%Inhomog/2 at the top, -%Inhomog/2 at the bottom.</summary>
    Linear = 0,

    /// <summary>The index change is set independently at the two interfaces: %Top and %Bottom
    /// are the percent index variations (relative to the host/mid index) at the top and bottom,
    /// blended through the layer by a selectable depth profile (Shape).</summary>
    Standard = 1,
}

/// <summary>Depth profile shapes for the Standard gradient: how the percent index change moves
/// from the top value to the bottom value across the layer. Each non-linear shape carries ONE
/// fittable parameter controlling its curvature.</summary>
public enum GradeProfile
{
    /// <summary>Straight line from %Top to %Bottom (no shape parameter).</summary>
    Linear = 0,

    /// <summary>Exponential saturation with fittable Rate a: w = (1-e^(-a x))/(1-e^(-a)).
    /// Positive a changes fast near the top and levels off toward the bottom; negative a flips
    /// the curvature; a → 0 approaches linear.</summary>
    Exponential = 1,

    /// <summary>Power law with fittable Power p: w = x^p. p &gt; 1 is slow near the top and fast
    /// near the bottom (p = 2 parabolic); p &lt; 1 the reverse; p = 1 linear.</summary>
    Parabolic = 2,

    /// <summary>Symmetric S-curve with fittable Steepness k: w = x^k / (x^k + (1-x)^k). Gentle at
    /// both interfaces, fastest mid-layer; larger k sharpens the transition; k = 1 linear.</summary>
    SCurve = 3,
}

/// <summary>Display names of the <see cref="GradeProfile"/> shapes (model screen, reports).</summary>
public static class GradeProfileNames
{
    public static string Label(GradeProfile p) => p switch
    {
        GradeProfile.Exponential => "Exponential",
        GradeProfile.Parabolic => "Parabolic",
        GradeProfile.SCurve => "S-curve",
        _ => "Linear",
    };
}

/// <summary>
/// Index-gradient wrapper: the layer is divided into <see cref="Slices"/> equal sub-layers whose
/// index varies with depth. Two modes:
/// <para><see cref="GradeType.Linear"/> — the complex index of each slice is scaled linearly from
/// +Inhomogeneity/2 % at the top interface to -Inhomogeneity/2 % at the bottom (a negative
/// percentage flips the gradient; the depth-averaged index is unchanged).</para>
/// <para><see cref="GradeType.Standard"/> — the percent index change (relative to the host/mid
/// index) is <see cref="TopPercent"/> at the top interface and <see cref="BottomPercent"/> at the
/// bottom, independently signed, blended through the layer by the selected <see cref="Profile"/>
/// shape.</para>
/// The slicing itself happens in the transfer-matrix core.
/// </summary>
public sealed class GradedModel : IMaterialModel
{
    /// <summary>The host material whose index is graded.</summary>
    [JsonProperty]
    public IMaterialModel Inner { get; set; }

    /// <summary>Linear vs Standard (EMA void) grading. Older saved models deserialize as Linear.</summary>
    [JsonProperty]
    public GradeType Type { get; set; } = GradeType.Linear;

    /// <summary>Depth profile for the Standard gradient's void fraction (ignored for Linear).</summary>
    [JsonProperty]
    public GradeProfile Profile { get; set; } = GradeProfile.Linear;

    /// <summary>
    /// Total index variation (percent) from the top to the bottom interface: the top of the layer
    /// is +p/2 % and the bottom -p/2 % relative to the host index. Fittable. Linear mode only.
    /// </summary>
    [JsonProperty]
    public Parameter Inhomogeneity { get; set; } = new("%Inhomog", 0.0, false, -100.0, 100.0, 0.5, "%");

    /// <summary>Percent index change at the TOP interface relative to the host/mid index
    /// (Standard mode; positive raises the index, negative lowers it). Fittable.</summary>
    [JsonProperty]
    public Parameter TopPercent { get; set; } = new("%Top", 0.0, false, -100.0, 100.0, 0, "%");

    /// <summary>Percent index change at the BOTTOM interface relative to the host/mid index
    /// (Standard mode). Fittable.</summary>
    [JsonProperty]
    public Parameter BottomPercent { get; set; } = new("%Bottom", 0.0, false, -100.0, 100.0, 0, "%");

    /// <summary>Exponential shape's rate a (Standard mode, Exponential profile). Fittable.</summary>
    [JsonProperty]
    public Parameter ShapeRate { get; set; } = new("Rate", 3.0, false, -10.0, 10.0, 0);

    /// <summary>Power-law shape's exponent p (Standard mode, Parabolic profile). Fittable.</summary>
    [JsonProperty]
    public Parameter ShapePower { get; set; } = new("Power", 2.0, false, 0.1, 10.0, 0);

    /// <summary>S-curve shape's steepness k (Standard mode, SCurve profile; symmetric about
    /// mid-layer by construction). Fittable.</summary>
    [JsonProperty]
    public Parameter ShapeSteepness { get; set; } = new("Steepness", 2.0, false, 0.2, 10.0, 0);

    /// <summary>The active shape's fittable parameter: Rate / Power / Steepness for the
    /// Exponential / Parabolic / S-curve profiles; null for Linear (no shape parameter) and for
    /// the Linear grade type.</summary>
    [JsonIgnore]
    public Parameter ActiveShapeParam => Type != GradeType.Standard ? null : Profile switch
    {
        GradeProfile.Exponential => ShapeRate,
        GradeProfile.Parabolic => ShapePower,
        GradeProfile.SCurve => ShapeSteepness,
        _ => null,
    };

    /// <summary>Number of equal-thickness slices used to discretize the gradient (not fittable).</summary>
    [JsonProperty]
    public Parameter Slices { get; set; } = new("Slices", 5, false, 2, 100, 1);

    [JsonIgnore]
    public int SliceCount => Math.Max(1, (int)Math.Round(Slices?.Value ?? 1));

    public MaterialType MaterialType => MaterialType.Graded;

    [JsonIgnore]
    public string DisplayName => $"Graded ({Inner?.DisplayName ?? "?"})";

    public bool HasEditableParameters => true;

    [JsonConstructor]
    public GradedModel([JsonProperty("Inner")] IMaterialModel inner = null)
    {
        Inner = inner;
    }

    /// <summary>Host optical constants; the per-slice grading is applied in the transfer-matrix core.</summary>
    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (Inner == null)
            throw new InvalidOperationException("GradedModel: host material (Inner) not defined.");
        return Inner.CalculateOpticalConstants(wavelengths, ctx);
    }

    /// <summary>
    /// Linear-mode index multiplier for slice <paramref name="slice"/> (0 = top), sampled at the
    /// slice midpoint: 1 + (p/100) * (1/2 - x), where x is the depth fraction from the top.
    /// </summary>
    public double SliceScale(int slice, int sliceCount)
    {
        if (sliceCount <= 1) return 1.0;
        double x = (slice + 0.5) / sliceCount;
        return 1.0 + (Inhomogeneity.Value / 100.0) * (0.5 - x);
    }

    /// <summary>Profile weight w(x) in [0,1] mapping depth fraction x (0 = top) onto the
    /// top-to-bottom blend: pct(x) = pctTop + (pctBottom - pctTop) * w(x). Shape curvature comes
    /// from the active shape parameter; every shape degrades gracefully to linear.</summary>
    private double ProfileWeight(double x)
    {
        switch (Profile)
        {
            case GradeProfile.Exponential:
            {
                double a = ShapeRate?.Value ?? 3.0;
                if (Math.Abs(a) < 1e-3) return x;   // a -> 0 limit IS the straight line
                return (1.0 - Math.Exp(-a * x)) / (1.0 - Math.Exp(-a));
            }

            case GradeProfile.Parabolic:
            {
                double p = Math.Max(0.01, ShapePower?.Value ?? 2.0);
                return Math.Pow(x, p);
            }

            case GradeProfile.SCurve:
            {
                double k = Math.Max(0.01, ShapeSteepness?.Value ?? 2.0);
                double xk = Math.Pow(x, k);
                double ik = Math.Pow(1.0 - x, k);
                double denom = xk + ik;
                return denom < 1e-300 ? x : xk / denom;
            }

            default:
                return x;
        }
    }

    /// <summary>Standard-mode percent index change at depth fraction <paramref name="x"/> from
    /// the TOP interface (x = 0 top, 1 bottom). Also drives the profile plot.</summary>
    public double PercentAtDepthFraction(double x)
    {
        x = Math.Clamp(x, 0.0, 1.0);
        double pTop = TopPercent?.Value ?? 0.0;
        double pBot = BottomPercent?.Value ?? 0.0;
        return pTop + (pBot - pTop) * ProfileWeight(x);
    }

    /// <summary>Standard-mode percent index change for slice <paramref name="slice"/> (0 = top),
    /// sampled at the slice midpoint.</summary>
    public double SlicePercent(int slice, int sliceCount)
    {
        double x = sliceCount <= 1 ? 0.5 : (slice + 0.5) / sliceCount;
        return PercentAtDepthFraction(x);
    }

    // A -100 % change would zero the index (and blow up the Fresnel math); floor the scale just
    // above zero so the model stays finite everywhere in the -100..100 bounds.
    private static double ScaleFor(double pct) => Math.Max(0.02, 1.0 + pct / 100.0);

    /// <summary>
    /// Complex index of slice <paramref name="slice"/> (0 = top) given the host index at one
    /// wavelength. Linear mode scales symmetrically about the host; Standard mode scales by the
    /// slice's profile-blended percent change. Called from the transfer-matrix core per slice and
    /// wavelength, so it is allocation-free.
    /// </summary>
    public Complex SliceIndex(Complex hostN, int slice, int sliceCount)
    {
        if (Type == GradeType.Linear)
            return hostN * SliceScale(slice, sliceCount);
        return hostN * ScaleFor(SlicePercent(slice, sliceCount));
    }

    /// <summary>Complex index right at the top or bottom interface (for the n/k display curves).</summary>
    public Complex InterfaceIndex(Complex hostN, bool top)
    {
        if (Type == GradeType.Linear)
            return hostN * (1.0 + (top ? 1.0 : -1.0) * Inhomogeneity.Value / 200.0);
        return hostN * ScaleFor(top ? TopPercent?.Value ?? 0.0 : BottomPercent?.Value ?? 0.0);
    }

    /// <summary>True when the gradient actually changes the index (drives the top/bottom display curves).</summary>
    [JsonIgnore]
    public bool HasVisibleGradient => Type == GradeType.Linear
        ? Math.Abs(Inhomogeneity?.Value ?? 0.0) > 1e-9
        : Math.Abs(TopPercent?.Value ?? 0.0) > 1e-9 || Math.Abs(BottomPercent?.Value ?? 0.0) > 1e-9;
}
