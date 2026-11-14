#nullable disable
using System;

namespace FilmSenseStudio.Model;

/// <summary>
/// The real background of an oscillator layer: ε∞ plus two Sellmeier-type poles, one in the UV (amplitude UVAmp at
/// UVEn) and one in the IR (amplitude IRAmp at 1 meV): Δε₁(E) = ε∞ + UVAmp/(UVEn² − E²) + IRAmp/(E_IR² − E²).
/// </summary>
public sealed class UniversalBackground : ParameterOwner
{
    public const double IREnEV = 1e-3;

    [Param] public Parameter Einf { get; private set; } = new("Einf", 1.0, false, 0.001, 10, unit: "e-inf");
    [Param] public Parameter UVAmp { get; private set; } = new("UVAmp", 0.0, false, 0.0, 1000);
    [Param] public Parameter UVEn { get; private set; } = new("UVEn", 11.0, false, 0.001, 15.0, unit: "eV");
    [Param] public Parameter IRAmp { get; private set; } = new("IRAmp", 0.0, false, 0.0, 100);

    /// <summary>Δε₁ at photon energy <paramref name="E"/> (eV).</summary>
    public double DeltaEps1(double E) => Einf.Value + Pole(UVAmp.Value, UVEn.Value, E) + Pole(IRAmp.Value, IREnEV, E);

    public UniversalBackground Clone() => DeepClone<UniversalBackground>();

    /// <summary>amp/(E0² − E²); a pole sitting exactly on E is kept finite (±1e-18 in the denominator).</summary>
    private static double Pole(double amp, double E0, double E)
    {
        if (amp == 0.0) return 0.0;
        const double floor = 1e-18;
        double gap = E0 * E0 - E * E;
        return amp / (Math.Abs(gap) < floor ? (double.IsNegative(gap) ? -floor : floor) : gap);
    }
}
