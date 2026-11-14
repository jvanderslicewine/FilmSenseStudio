#nullable disable
using System;

namespace FilmSenseStudio.Model.Oscillators;

/// <summary>
/// Drude free-carrier term (the En→0 limit of a Lorentz oscillator: no restoring force). Parameterised
/// by the plasma energy Ep (eV) and the broadening Br (eV) — the same convention as the Film Sense
/// "Drude" layer (Ep≡wp, Br≡G), so the two simulate identically. In photon-energy form:
/// <para>Δε(E) = −Ep² / (E² + i·Br·E)</para>
/// giving:
/// <para>ε₁ = −Ep² / (E² + Br²),&#160;&#160;&#160;ε₂ = Ep²·Br / (E·(E² + Br²))</para>
/// ε₁ goes strongly negative at low energy (metallic) and ε₂ rises toward the IR (free-carrier absorption).
/// </summary>
public sealed class DrudeOscillator : OscillatorBase
{
    public override OscillatorType Type => OscillatorType.Drude;

    /// <summary>Plasma energy ℏωp (eV). Typical metal ωp ≈ 10¹⁶ rad/s ⇒ ~9 eV (visible/UV).</summary>
    [Param] public Parameter Ep { get; private set; } = new("Ep", 9.0, false, 0.01, 100.0, unit: "eV");
    /// <summary>
    /// Drude broadening (damping) energy Br (eV) — equivalent to the Film Sense "G". Relates to the carrier
    /// scattering time τ by Br = ℏ/τ (ℏ = 0.658212 eV·fs), so Br = 0.1 eV ⇔ τ ≈ 6.6 fs. Typical metal /
    /// TCO values are ~0.02–0.5 eV.
    /// </summary>
    [Param] public Parameter Br { get; private set; } = new("Br", 0.1, false, 1e-4, 20.0, unit: "eV");

    public DrudeOscillator() { }

    public DrudeOscillator(double ep, double br, bool enabled = false)
    {
        Ep.Value = ep; Ep.Fit = false;
        Br.Value = br; Br.Fit = false;
        Enabled = enabled;
    }

    public override (double de1, double de2) EvaluateEpsilon(double E)
    {
        double ep2 = Ep.Value * Ep.Value;
        double br = Math.Max(Br.Value, 1e-30); // broadening energy [eV] (FS "G")
        double e2 = E * E;
        double denom = e2 + br * br;
        if (denom < 1e-30) return (0.0, 0.0);
        double de1 = -ep2 / denom;
        double de2 = E > 1e-9 ? ep2 * br / (E * denom) : 0.0; // ε₂ diverges as E→0 (free carriers); guard the origin
        return (de1, de2);
    }

    public override OscillatorBase Clone() => this.DeepClone<DrudeOscillator>();
}
