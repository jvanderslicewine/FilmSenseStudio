#nullable disable
using System;
using System.Linq;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// An effective-medium layer: 2 or 3 constituents (a material, void, or another layer's index) mixed by
/// <see cref="Method"/> (see <see cref="EMAUtils"/>). With two constituents the first one's share is 1 − f₂, so
/// "% material 2" is the single mixing knob.
/// </summary>
public sealed class EMAModel : IMaterialModel
{
    [JsonConstructor]
    public EMAModel([JsonProperty("Params")] EMAParameters @params)
    {
        Params = @params ?? new EMAParameters();
    }

    public EMAModel() : this(new EMAParameters()) { }

    // Member order is the JSON field order of saved models; keep it.
    public MaterialType MaterialType => MaterialType.EMA;

    [JsonProperty] public EMAParameters Params { get; set; } = new EMAParameters();
    [JsonProperty] public EMAMethod Method { get; set; } = EMAMethod.Bruggeman;

    /// <summary>Set (and saved) when the Roughness toggle created this layer.</summary>
    [JsonProperty]
    public bool IsRoughnessLayer { get; set; }

    /// <summary>
    /// The auto-generated surface-roughness layer (as opposed to a user-built film EMA, which may itself contain void
    /// or coupled constituents). Files saved before <see cref="IsRoughnessLayer"/> existed are recognized by the old
    /// roughness signature: a void plus a coupled constituent, fractions on the 0-1 scale (film EMAs use percent,
    /// Max = 100).
    /// </summary>
    [JsonIgnore]
    public bool IsRoughness => IsRoughnessLayer || LooksLikeOldRoughness(Params?.Constituents);

    /// <summary>
    /// An interfacial layer (the FS-1's INTERFACIAL layer type): a Bruggeman mix of the layers directly below and
    /// above it, "%Mix" being the share of the layer above. Its two constituents always follow those neighbors
    /// (<see cref="ModelObject.AnchorInterfacialToNeighbors"/>). Saved only when set, so other models' files are unchanged.
    /// </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool IsInterfacialLayer { get; set; }

    [JsonIgnore] public string DisplayName => IsInterfacialLayer ? "Interfacial" : $"EMA ({Method})";
    public bool HasEditableParameters => true;

    private static bool LooksLikeOldRoughness(System.Collections.Generic.List<EMAConstituent> parts) =>
        parts is { Count: >= 2 }
        && parts.Any(c => c is { IsVoid: true })
        && parts.Any(c => c != null && c.CoupledLayerIndex >= 0)
        && parts.All(c => (c?.Fraction?.Max ?? 1.0) <= 1.5);

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (wavelengths == null || wavelengths.Length == 0)
            throw new ArgumentException("wavelengths must be non-empty.");
        Params.Validate();

        var parts = Params.Constituents;
        int count = wavelengths.Length;
        var share = new double[parts.Count];
        var index = new Complex[parts.Count][];
        for (int c = 0; c < parts.Count; c++)
        {
            share[c] = ShareOf(parts[c]);
            index[c] = IndexOf(parts[c], c, wavelengths, ctx);
        }
        if (parts.Count == 2) share[0] = 1.0 - share[1];

        var n = new double[count];
        var k = new double[count];
        var N = new Complex[count];
        var eps = new Complex[parts.Count];
        for (int w = 0; w < count; w++)
        {
            for (int c = 0; c < parts.Count; c++) eps[c] = index[c][w] * index[c][w];
            Complex root = Complex.Sqrt(Mix(eps, share));
            if (root.Imaginary > 0) root = -root;   // the branch with k ≥ 0
            N[w] = root;
            n[w] = root.Real;
            k[w] = -root.Imaginary;
        }

        return (n, k, N);
    }

    private Complex Mix(Complex[] eps, double[] share) => Method switch
    {
        EMAMethod.Bruggeman => EMAUtils.BruggemanEMA(eps, share, Params.EffectiveDepolarization),
        EMAMethod.Looyenga => EMAUtils.LooyengaEMA(eps, share),
        EMAMethod.MaxwellGarnett => EMAUtils.MaxwellGarnettEMA(eps, share),
        EMAMethod.Linear => EMAUtils.LinearEMA(eps, share),
        _ => throw new NotSupportedException($"EMA method {Method} not implemented."),
    };

    /// <summary>Volume fraction 0-1: film EMAs author percent (range up to 100), the roughness EMA a 0-1 fraction.</summary>
    private static double ShareOf(EMAConstituent c)
    {
        double v = c.Fraction?.Value ?? 0.0;
        return c.Fraction != null && c.Fraction.Max > 1.5 ? v / 100.0 : v;
    }

    private static Complex[] IndexOf(EMAConstituent c, int position, double[] wavelengths, IOpticalContext ctx)
    {
        if (c.IsVoid || (c.CoupledLayerIndex < 0 && c.Material == null))   // void, or not chosen yet in the editor
            return Enumerable.Repeat(new Complex(1, 0), wavelengths.Length).ToArray();
        if (c.CoupledLayerIndex < 0)
            return c.Material.CalculateOpticalConstants(wavelengths, ctx).N;
        if (ctx == null || !ctx.TryGetLayerN(c.CoupledLayerIndex, out var other) || other == null)
            throw new InvalidOperationException(
                $"EMA constituent {position} requires coupled layer {c.CoupledLayerIndex}, but it is not available in context.");
        return other;
    }
}
