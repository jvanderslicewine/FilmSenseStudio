namespace FilmSenseStudio.Model.Oscillators;

/// <summary>Oscillator kinds. The numeric values appear in saved models, so new kinds go at the end.</summary>
public enum OscillatorType
{
    TaucLorentz,
    Gaussian,
    CodyLorentz,
    Lorentz,
    Drude,
    Unknown,
}
