using System;

namespace FilmSenseStudio.Services;

/// <summary>The connected instrument's unit name, as production uses it (fs40.local → fs40): the run-file
/// folder name, the production-history unit and the Calibration Required key. Unit names are reused; the
/// serial number is generally not assigned yet when a system is calibrated.</summary>
public static class ConnectedUnit
{
    public static string Name
    {
        get
        {
            string unit = (InstrumentSettings.Current.Address ?? "").Trim();
            if (unit.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) unit = unit[..^6];
            foreach (char bad in System.IO.Path.GetInvalidFileNameChars()) unit = unit.Replace(bad, '_');
            return string.IsNullOrWhiteSpace(unit) ? "unknown-unit" : unit;
        }
    }
}
