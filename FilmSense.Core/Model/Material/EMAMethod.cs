namespace FilmSenseStudio.Model;

/// <summary>Mixing rule of an <see cref="EMAModel"/> (numeric values are stored in saved models).</summary>
public enum EMAMethod
{
    Bruggeman,
    MaxwellGarnett,
    Looyenga,
    /// <summary>Volume average of the permittivities.</summary>
    Linear,
}
