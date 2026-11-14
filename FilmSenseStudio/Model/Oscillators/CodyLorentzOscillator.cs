#nullable disable
using System;

namespace FilmSenseStudio.Model.Oscillators;

/// <summary>
/// Placeholder for the Cody-Lorentz oscillator (A. S. Ferlauto et al., J. Appl. Phys. 92, 2424 (2002)): the
/// parameter set exists so models naming it still load and edit, but the dispersion is not implemented — it adds
/// nothing to ε.
/// </summary>
[Serializable]
public sealed class CodyLorentzOscillator : OscillatorBase
{
    public override OscillatorType Type => OscillatorType.CodyLorentz;

    [Param] public Parameter Amp { get; private set; } = new("Amp", 10.0, false, 0.001, 1000);
    [Param] public Parameter Br { get; private set; } = new("Br", 0.1, false, 0.0001, 1000);
    [Param] public Parameter En { get; private set; } = new("En", 3.0, false, 0.0001, 15.000);
    [Param] public Parameter Eg { get; private set; } = new("Eg", 1.0, false, 0.0001, 15.000);
    [Param] public Parameter Ep { get; private set; } = new("Ep", 1.0, false, 0.001, 1000);
    [Param] public Parameter Et { get; private set; } = new("Et", 0.0, false, 0.0, 15.000);
    [Param] public Parameter Eu { get; private set; } = new("Eu", 0.5, false, 0.02, 2.0);

    public override (double de1, double de2) EvaluateEpsilon(double E) => (0.0, 0.0);

    public override OscillatorBase Clone() => this.DeepClone<CodyLorentzOscillator>();
}
