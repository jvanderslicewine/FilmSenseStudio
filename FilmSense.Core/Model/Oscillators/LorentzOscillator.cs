#nullable disable
using System;

namespace FilmSenseStudio.Model.Oscillators;

/// <summary>
/// Classical Lorentz oscillator (a damped harmonic bound charge), in the Film Sense convention where the
/// amplitude <c>Amp</c> is the static (E→0) dielectric contribution: ε₁(0) = Amp. E, En, Br in eV:
/// <para>Δε(E) = Amp·En² / (En² − E² − i·Br·E)</para>
/// which gives, with D = (En²−E²)² + (Br·E)²:
/// <para>ε₁ = Amp·En²·(En²−E²) / D,&#160;&#160;&#160;ε₂ = Amp·En²·Br·E / D</para>
/// identical to the Film Sense "Lorentz" term (En = resonance energy ω₀, Br = damping Γ). The classical
/// oscillator strength 4πNe²/m equals Amp·En²; the peak ε₂ at E=En is Amp·En/Br.
/// </summary>
public sealed class LorentzOscillator : OscillatorBase
{
    public override OscillatorType Type => OscillatorType.Lorentz;

    /// <summary>Static (E→0) dielectric contribution of this oscillator (dimensionless) — the Film Sense
    /// "Amp": ε₁(0) = Amp. (Equals the classical oscillator strength 4πNe²/m divided by En².)</summary>
    [Param] public Parameter Amp { get; private set; } = new("Amp", 1.0, false, 0.0, 1000.0);
    /// <summary>Broadening Γ (eV).</summary>
    [Param] public Parameter Br { get; private set; } = new("Br", 0.2, false, 1e-4, 1000, unit: "eV");
    /// <summary>Resonance energy ω₀ (eV).</summary>
    [Param] public Parameter En { get; private set; } = new("En", 3.5, false, 1e-4, 15.0, unit: "eV");

    public LorentzOscillator() { }

    public LorentzOscillator(double amp, double br, double en, bool enabled = false)
    {
        Amp.Value = amp; Amp.Fit = false;
        Br.Value = br; Br.Fit = false;
        En.Value = en; En.Fit = false;
        Enabled = enabled;
    }

    public override (double de1, double de2) EvaluateEpsilon(double E)
    {
        double en2 = En.Value * En.Value;
        double A = Amp.Value * en2;       // FS convention: Amp is the static (E→0) contribution ε₁(0)
        double br = Br.Value;
        double diff = en2 - E * E;
        double D = diff * diff + br * br * E * E;
        if (D < 1e-30) return (0.0, 0.0);
        double de1 = A * diff / D;
        double de2 = A * br * E / D;
        return (de1, de2);
    }

    public override OscillatorBase Clone() => this.DeepClone<LorentzOscillator>();
}
