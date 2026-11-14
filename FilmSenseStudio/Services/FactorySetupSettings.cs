using System;
using Windows.Storage;

namespace FilmSenseStudio.Services;

/// <summary>
/// Persisted Factory Setup mode preferences. Factory Setup is a technician-only screen (hosting
/// production tools like wavelength calibration) hidden until enabled in Options; optionally the
/// app opens directly on it at launch.
/// </summary>
public sealed class FactorySetupSettings
{
    public static FactorySetupSettings Current { get; } = new();

    /// <summary>Password required to ENABLE Factory Setup mode (turning it off is free). A light
    /// gate keeping production tools away from end users — not a security boundary.</summary>
    public const string FactoryPassword = "fsFMpw";

    private const string KeyModeEnabled = "FactorySetup.ModeEnabled";
    private const string KeyOpenOnStartup = "FactorySetup.OpenOnStartup";

    private bool _modeEnabled;
    private bool _openOnStartup;

    private FactorySetupSettings() => Load();

    public event EventHandler? Changed;

    /// <summary>Shows the Factory Setup item in the navigation rail.</summary>
    public bool ModeEnabled
    {
        get => _modeEnabled;
        set => SetValue(ref _modeEnabled, value, KeyModeEnabled);
    }

    /// <summary>Open the Factory Setup screen when the app launches (only while ModeEnabled).</summary>
    public bool OpenOnStartup
    {
        get => _openOnStartup;
        set => SetValue(ref _openOnStartup, value, KeyOpenOnStartup);
    }

    private void SetValue<T>(ref T field, T value, string key)
    {
        if (Equals(field, value)) return;
        field = value;
        TryPersist(key, value);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Load()
    {
        try
        {
            var v = ApplicationData.Current.LocalSettings.Values;
            if (v.TryGetValue(KeyModeEnabled, out var m) && m is bool mv) _modeEnabled = mv;
            if (v.TryGetValue(KeyOpenOnStartup, out var o) && o is bool ov) _openOnStartup = ov;
        }
        catch
        {
            // Unpackaged / no storage: use defaults.
        }
    }

    private static void TryPersist(string key, object? value)
    {
        if (value is null) return;
        try
        {
            ApplicationData.Current.LocalSettings.Values[key] = value;
        }
        catch
        {
            // Ignore persistence failures.
        }
    }
}
