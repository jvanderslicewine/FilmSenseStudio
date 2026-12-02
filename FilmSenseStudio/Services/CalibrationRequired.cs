using System;

namespace FilmSenseStudio.Services;

/// <summary>
/// "Calibration Required": set for a unit when a real run of its factory Wavelength Calibration procedure starts, and
/// kept when it is cancelled or fails (the instrument may be left part-calibrated — e.g. after a straight-through
/// calibration its reflection calibration is zeroed; a crash or a closed app leaves it set too). While set, measuring is
/// disabled and the status line above Measure says "Calibration Required". Cleared when the procedure completes or a
/// System Calibration (not one with the source waveplate) succeeds.
/// Kept in the app settings per unit name, so restarting the software does not bypass it.
/// </summary>
public static class CalibrationRequired
{
    private const string KeyPrefix = "CalibrationRequired.";

    /// <summary>Raised when any unit's flag changes.</summary>
    public static event Action? Changed;

    private static string Key(string unit) => KeyPrefix + unit.Trim().ToLowerInvariant();

    public static bool IsRequired(string unit)
    {
        try { return Windows.Storage.ApplicationData.Current.LocalSettings.Values[Key(unit)] is true; }
        catch { return false; }
    }

    /// <summary>For the connected instrument.</summary>
    public static bool IsRequiredForConnected => IsRequired(ConnectedUnit.Name);

    public static void Set(string unit, string reason)
    {
        try { Windows.Storage.ApplicationData.Current.LocalSettings.Values[Key(unit)] = true; }
        catch (Exception ex) { AppLog.Error("Calibration Required: saving the flag failed", ex); }
        AppLog.Warn($"Calibration Required set for {unit}: {reason}");
        Changed?.Invoke();
    }

    public static void Clear(string unit, string reason)
    {
        if (!IsRequired(unit)) return;
        try { Windows.Storage.ApplicationData.Current.LocalSettings.Values.Remove(Key(unit)); }
        catch (Exception ex) { AppLog.Error("Calibration Required: clearing the flag failed", ex); }
        AppLog.Info($"Calibration Required cleared for {unit}: {reason}");
        Changed?.Invoke();
    }
}
