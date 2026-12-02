// Stand-ins for the engine's Services the physics sources touch (FsPhysics compiles only the physics folders of
// FilmSense.Core, not its settings, logging and unit services).
using System;

namespace FilmSenseStudio.Services
{
    /// <summary>The process-wide LED quadrature (the app's default, FS-1's adaptive "FilmSense" integration). Engine never
    /// sets it: each handle passes its own quadrature to Optimize.</summary>
    public sealed class AnalysisSettings
    {
        public static AnalysisSettings Current { get; } = new();
        public FilmSenseStudio.Data.LedQuadratureDensity LedQuadrature { get; set; } = FilmSenseStudio.Data.LedQuadratureDensity.FilmSense;
        public bool RoughnessStealing { get; set; }
        public bool ResolveRoughnessApproachForData(int wavelengthCount) => wavelengthCount > 12;
    }

    public static class AppLog
    {
        public static void Info(string message) { }
        public static void Warn(string message) { }
        public static void Error(string message, Exception ex = null) { }
    }

    public sealed record FsParameter(string Name, float Value);

    public static class UnitConverter
    {
        public static string Format(double value) => value.ToString("G");
        public static string WavelengthSuffix => "nm";
        public static double WavelengthToDisplay(double nm) => nm;
        public static string PrimaryOpticalLabel => "n";
        public static string SecondaryOpticalLabel => "k";
        public static (double[] primary, double[] secondary) OpticalToDisplay(double[] n, double[] k) => (n, k);
    }
}
