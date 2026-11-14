namespace FilmSenseStudio.Analysis;

/// <summary>The wavelength grid (nm) model spectra use when there is no measured data to follow.</summary>
public static class AnalysisDefaults
{
    public const double MinWavelength = 200.0;
    public const double MaxWavelength = 1000.0;
    public const double WavelengthStep = 10.0;
}
