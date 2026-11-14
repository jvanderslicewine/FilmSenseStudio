#nullable disable
namespace FilmSenseStudio.Model.Oscillators;

/// <summary>A Tauc-Lorentz oscillator (see <see cref="TaucLorentzModel"/>): amplitude, resonance, broadening, gap.</summary>
public sealed class TaucLorentzOscillator : OscillatorBase
{
    public TaucLorentzOscillator() { }

    public TaucLorentzOscillator(double amp, double br, double en, double eg, bool enabled = false)
    {
        Configure(Amp, amp, 0.0001, 1000);
        Configure(Br, br, 0.0001, 1000);
        Configure(En, en, 0.001, 15.0);
        Configure(Eg, eg, 0.001, 15.0);
        Enabled = enabled;
    }

    public override OscillatorType Type => OscillatorType.TaucLorentz;

    // Rows in the Jellison-Modine / Film Sense order A, E0, C, Eg (En = E0, Br = C), so a layer read from an FS file
    // lines up row for row with the FS software's own panel.
    [Param] public Parameter Amp { get; private set; } = new("Amp", 10.0, false, 0.001, 1000);
    [Param] public Parameter En { get; private set; } = new("En", 3.5, false, 0.0001, 15.0, unit: "eV");
    [Param] public Parameter Br { get; private set; } = new("Br", 0.1, false, 0.0001, 1000, unit: "eV");
    [Param] public Parameter Eg { get; private set; } = new("Eg", 1.8, false, 0.0001, 15.0, unit: "eV");

    public override (double de1, double de2) EvaluateEpsilon(double E)
    {
        double a = Amp.Value, e0 = En.Value, c = Br.Value, gap = Eg.Value;
        // the oscillator alone: no background, no poles
        return (TaucLorentzModel.CalculateEps1(E, gap, e0, c, a, 0.0, 0.0, 0.0, 0.0), TaucLorentzModel.CalculateEps2(E, gap, e0, c, a));
    }

    public override OscillatorBase Clone() => this.DeepClone<TaucLorentzOscillator>();

    private static void Configure(Parameter p, double value, double min, double max)
    {
        p.Value = value;
        p.Min = min;
        p.Max = max;
        p.Fit = false;
    }
}
