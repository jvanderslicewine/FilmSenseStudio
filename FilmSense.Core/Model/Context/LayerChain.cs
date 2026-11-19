#nullable disable
using System;
using System.Numerics;

namespace FilmSenseStudio.Model.Context;

/// <summary>
/// The optical constants of a stack's layers on one wavelength grid, each computed when first needed. A layer that
/// reads another layer's constants (a Coupled layer, an EMA constituent coupled to a layer) gets that layer computed
/// first, wherever it sits in the stack, so a layer can be coupled to any other one. A circular coupling (a layer
/// that ends up depending on itself) is reported. Layers given up front (<see cref="Use"/>, a cache) are used as given.
/// </summary>
public sealed class LayerChain : IOpticalContext
{
    private readonly Func<int, IMaterialModel> _material;
    private readonly double[] _wavelengths;
    private readonly bool[] _computing;
    private int _current = -1;

    /// <param name="count">Number of layers (the indices layers refer to each other by are 0 .. count − 1).</param>
    /// <param name="material">Layer i's material.</param>
    public LayerChain(int count, Func<int, IMaterialModel> material, double[] wavelengths)
    {
        _material = material;
        _wavelengths = wavelengths;
        _computing = new bool[count];
        N = new Complex[count][];
        Ne = new Complex[count][];
    }

    /// <summary>A model's whole stack: the front layers from the substrate up, then the backside films. That combined
    /// index is how layers refer to each other (a front layer can be coupled to a backside film and vice versa).</summary>
    public static LayerChain For(ModelObject m, double[] wavelengths)
    {
        int front = m.Layers.Count;
        return new LayerChain(front + (m.BacksideLayers?.Count ?? 0),
            i => (i < front ? m.Layers[i] : m.BacksideLayers[i - front]).Material, wavelengths);
    }

    /// <summary>Complex index N = n − ik of each layer (null until computed).</summary>
    public Complex[][] N { get; }

    /// <summary>Extraordinary index of each uniaxial layer (null for the others).</summary>
    public Complex[][] Ne { get; }

    /// <summary>True once a layer has read a layer with a higher index (computed after it in stack order).</summary>
    public bool HasForwardReferences { get; private set; }

    /// <summary>Takes layer <paramref name="i"/>'s constants as given instead of computing them.</summary>
    public void Use(int i, Complex[] n, Complex[] ne)
    {
        N[i] = n;
        Ne[i] = ne;
    }

    public bool TryGetLayerN(int layerIndex, out Complex[] n)
    {
        if (layerIndex < 0 || layerIndex >= N.Length) { n = null; return false; }
        if (_current >= 0 && layerIndex > _current) HasForwardReferences = true;
        n = Get(layerIndex);
        return n != null;
    }

    /// <summary>Layer <paramref name="i"/>'s N, computing it (and whatever it reads) if it hasn't been.</summary>
    public Complex[] Get(int i)
    {
        if (N[i] != null) return N[i];
        if (_computing[i])
            throw new InvalidOperationException(
                "Coupled layers: circular coupling. A layer is coupled, directly or through other layers, to itself.");

        _computing[i] = true;
        int outer = _current;
        _current = i;
        try
        {
            var mat = _material(i);
            N[i] = mat.CalculateOpticalConstants(_wavelengths, this).N;
            if (mat is UniaxialModel uniaxial) Ne[i] = uniaxial.CalculateExtraordinaryOpticalConstants(_wavelengths, this).N;
        }
        finally
        {
            _current = outer;
            _computing[i] = false;
        }
        return N[i];
    }

    /// <summary>Computes every layer not yet computed.</summary>
    public LayerChain ComputeAll()
    {
        for (int i = 0; i < N.Length; i++) Get(i);
        return this;
    }
}
