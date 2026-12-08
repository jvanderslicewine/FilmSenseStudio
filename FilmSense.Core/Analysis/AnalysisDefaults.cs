namespace FilmSenseStudio.Analysis;

/// <summary>The wavelength grid (nm) model spectra use when there is no measured data to follow.</summary>
public static class AnalysisDefaults
{
    public const double MinWavelength = 200.0;
    public const double MaxWavelength = 1000.0;
    public const double WavelengthStep = 10.0;

    /// <summary>The FS-8's eight LED wavelengths (nm, nominal): where the n/k plot shows its "data wavelength" dots
    /// when no data is loaded.</summary>
    public static readonly double[] Fs8LedWavelengths = { 370, 450, 525, 595, 660, 735, 850, 950 };
}
