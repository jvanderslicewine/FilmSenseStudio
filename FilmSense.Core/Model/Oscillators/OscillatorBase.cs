#nullable disable
using System;

namespace FilmSenseStudio.Model.Oscillators;

/// <summary>One term of an oscillator layer: its contribution (Δε₁, Δε₂) to the dielectric function.</summary>
public abstract class OscillatorBase : ParameterOwner
{
    /// <summary>A disabled oscillator adds nothing (its parameters are kept).</summary>
    public bool Enabled { get; set; } = true;

    public abstract OscillatorType Type { get; }

    public string Label => Type.ToString();

    /// <summary>(Δε₁, Δε₂) at photon energy <paramref name="E"/> (eV).</summary>
    public abstract (double de1, double de2) EvaluateEpsilon(double E);

    /// <summary>The same at many energies; types with a faster batched form override it.</summary>
    public virtual void EvaluateEpsilon(ReadOnlySpan<double> energyEV, Span<double> de1, Span<double> de2)
    {
        for (int i = 0; i < energyEV.Length; i++)
        {
            var (a, b) = EvaluateEpsilon(energyEV[i]);
            de1[i] = a;
            de2[i] = b;
        }
    }

    public abstract OscillatorBase Clone();
}
