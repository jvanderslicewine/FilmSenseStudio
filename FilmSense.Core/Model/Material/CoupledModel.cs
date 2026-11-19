#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Copies N(lambda) from another layer. Two modes:
/// <list type="bullet">
/// <item>WITHIN-MODEL (<see cref="TargetSampleIndex"/> &lt; 0): reads the target layer's constants from
/// the <see cref="IOpticalContext"/> (a <see cref="LayerChain"/>, which computes the target first), so the
/// target can be any other layer, above or below.</item>
/// <item>CROSS-SAMPLE (<see cref="TargetSampleIndex"/> &gt;= 0, MSA): mirrors a layer of ANOTHER
/// sample's model. The runtime <see cref="TargetModel"/> reference is bound by
/// Optimize.BindCrossSampleLayerCouplings before fits/generates; the target layer (and whatever it reads)
/// is computed here at the requested wavelengths, so any wavelength grid (including the LED quadrature)
/// works and there is no stack-order constraint.</item>
/// </list>
/// </summary>
public sealed class CoupledModel : IMaterialModel
{
    // Member order is the JSON field order of saved models; keep it.
    /// <summary>Index of the mirrored layer; -1 until one is chosen.</summary>
    public int TargetLayerIndex { get; set; } = -1;

    /// <summary>Sample (store/fit list) index of the model whose layer is mirrored, or -1 for the own
    /// model. Cross-sample couplings are per-sample designations (never synced across samples).</summary>
    public int TargetSampleIndex { get; set; } = -1;

    /// <summary>Runtime-only reference to the target sample's model (cross-sample mode). Re-bound by
    /// Optimize.BindCrossSampleLayerCouplings whenever the sample set is known; never serialized.</summary>
    [JsonIgnore]
    public ModelObject TargetModel { get; set; }

    public MaterialType MaterialType => MaterialType.Coupled;

    public string DisplayName => TargetSampleIndex >= 0
        ? $"Coupled -> S{TargetSampleIndex + 1}.L{TargetLayerIndex}"
        : $"Coupled -> {TargetLayerIndex}";

    public bool HasEditableParameters => true;

    // Guards circular cross-sample layer couplings (A.L2 -> B.L2 -> A.L2 would otherwise recurse).
    [ThreadStatic]
    private static int _resolveDepth;

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (TargetLayerIndex < 0) throw new InvalidOperationException("Coupled layer: no target layer is set.");

        Complex[] N;
        if (TargetSampleIndex >= 0)
        {
            // Cross-sample: compute the TARGET model's layer chain (0..target) at these wavelengths.
            var tm = TargetModel;
            if (tm == null)
                throw new InvalidOperationException(
                    $"Coupled layer: sample {TargetSampleIndex + 1} is not available. Cross-sample layer " +
                    "coupling needs the multi-sample set loaded (the target sample may have been removed).");
            if (TargetLayerIndex >= tm.Layers.Count)
                throw new InvalidOperationException(
                    $"Coupled layer: sample {TargetSampleIndex + 1} has no layer {TargetLayerIndex}.");

            if (_resolveDepth > 8)
                throw new InvalidOperationException("Coupled layer: circular layer coupling detected.");
            _resolveDepth++;
            try
            {
                N = LayerChain.For(tm, wavelengths).Get(TargetLayerIndex);
            }
            finally
            {
                _resolveDepth--;
            }
        }
        else if (ctx == null || !ctx.TryGetLayerN(TargetLayerIndex, out N) || N == null)
        {
            throw new InvalidOperationException(
                $"Coupled layer: target layer {TargetLayerIndex} doesn't exist (it may have been removed). " +
                "Couple the layer to another one, or detach it.");
        }

        return (Array.ConvertAll(N, z => z.Real), Array.ConvertAll(N, z => -z.Imaginary), N);
    }
}
