using System;

namespace FilmSenseStudio.Services;

/// <summary>
/// Persisted instrument preferences shown in Options: network address, simulation toggle, default
/// acquisition time, and default analysis-model name. The Measurement panel reads these on load.
/// </summary>
public sealed class InstrumentSettings
{
    public static InstrumentSettings Current { get; } = new();

    private const string KeyAddress = "Instrument.Address";
    private const string KeyAddressMigrated = "Instrument.AddressMigrated";
    private const string KeyUseSim = "Instrument.UseSimulation";
    private const string KeyAutoConnect = "Instrument.AutoConnect";
    private const string KeyAcqTime = "Instrument.AcqTimeSeconds";
    private const string KeyAcqTimeUnit = "Instrument.AcqTimeUnit";
    private const string KeyRecycleDays = "Instrument.RecycleBinDays";
    private const string KeyNameAtMeas = "Instrument.NameAtMeasurement";
    private const string KeyDefaultModel = "Instrument.DefaultModel";
    private const string KeyHighAccuracy = "Instrument.HighAccuracy";
    private const string KeySimWaveplate = "Instrument.SimulateSourceWaveplate";

    private string _address = "169.254.1.1";
    private bool _useSimulation;
    private bool _autoConnect = true;
    private double _acquisitionTimeSeconds = 2.5;
    private int _acquisitionTimeUnitIndex = -1;
    private int _recycleBinDays = 30;
    private bool _nameAtMeasurement;
    private string _defaultModel = string.Empty;
    private bool _highAccuracy = true;
    private bool _simulateSourceWaveplate;

    private InstrumentSettings() => Load();

    public event EventHandler? Changed;

    public string Address
    {
        get => _address;
        set => SetValue(ref _address, value ?? string.Empty, KeyAddress);
    }

    public bool UseSimulation
    {
        get => _useSimulation;
        set => SetValue(ref _useSimulation, value, KeyUseSim);
    }

    public bool AutoConnect
    {
        get => _autoConnect;
        set => SetValue(ref _autoConnect, value, KeyAutoConnect);
    }

    public double AcquisitionTimeSeconds
    {
        get => _acquisitionTimeSeconds;
        set
        {
            if (double.IsFinite(value)) SetValue(ref _acquisitionTimeSeconds, value <= 0 ? 0.1 : value, KeyAcqTime);   // not a cleared box's NaN
        }
    }

    /// <summary>Measurement-time display unit last used (0 = s, 1 = ms, 2 = µs); -1 = never set (auto-pick).</summary>
    public int AcquisitionTimeUnitIndex
    {
        get => _acquisitionTimeUnitIndex;
        set => SetValue(ref _acquisitionTimeUnitIndex, value is >= 0 and <= 2 ? value : -1, KeyAcqTimeUnit);
    }

    /// <summary>Days a deleted measurement stays in the measurement history's recycle bin before it is purged.</summary>
    public int RecycleBinDays
    {
        get => _recycleBinDays;
        set => SetValue(ref _recycleBinDays, Math.Clamp(value, 1, 3650), KeyRecycleDays);
    }

    /// <summary>Ask for a name for each measurement as soon as it is captured (else it gets a timestamp name).</summary>
    public bool NameAtMeasurement
    {
        get => _nameAtMeasurement;
        set => SetValue(ref _nameAtMeasurement, value, KeyNameAtMeas);
    }

    public string DefaultModel
    {
        get => _defaultModel;
        set => SetValue(ref _defaultModel, value ?? string.Empty, KeyDefaultModel);
    }

    /// <summary>Single and Real Time measure with high accuracy (the FS-1's Zone Average, on by default there too).</summary>
    public bool HighAccuracy
    {
        get => _highAccuracy;
        set => SetValue(ref _highAccuracy, value, KeyHighAccuracy);
    }

    /// <summary>The simulated instrument has the source waveplate rotator (a fs50-like plate): its straight-through
    /// calibration is the plate's and Mueller runs measure all 16 elements. Read at the simulator's connect, as the real
    /// instrument detects its rotator when its software starts.</summary>
    public bool SimulateSourceWaveplate
    {
        get => _simulateSourceWaveplate;
        set => SetValue(ref _simulateSourceWaveplate, value, KeySimWaveplate);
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
            var v = SettingsStore.Values;
            if (v.TryGetValue(KeyAddress, out var a) && a is string asv && !string.IsNullOrWhiteSpace(asv)) _address = asv;

            // One-time migration: the mDNS name "fs44.local" resolves unreliably on some networks
            // (intermittent "No such host"). Prefer the link-local dotted IP, which is robust. Saved, with a flag,
            // so it runs once: a host name entered later survives restarts.
            if (!(v.TryGetValue(KeyAddressMigrated, out var mg) && mg is true))
            {
                if (string.Equals(_address, "fs44.local", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(_address, "fs.local", StringComparison.OrdinalIgnoreCase))
                {
                    _address = "169.254.1.1";
                    TryPersist(KeyAddress, _address);
                }
                TryPersist(KeyAddressMigrated, true);
            }
            if (v.TryGetValue(KeyUseSim, out var s) && s is bool sv) _useSimulation = sv;
            if (v.TryGetValue(KeyAutoConnect, out var ac) && ac is bool acv) _autoConnect = acv;
            if (v.TryGetValue(KeyAcqTime, out var t) && t is double tv && tv > 0 && double.IsFinite(tv)) _acquisitionTimeSeconds = tv;
            if (v.TryGetValue(KeyNameAtMeas, out var nm) && nm is bool nmv) _nameAtMeasurement = nmv;
            if (v.TryGetValue(KeyRecycleDays, out var rd) && rd is int rdv && rdv >= 1) _recycleBinDays = rdv;
            if (v.TryGetValue(KeyAcqTimeUnit, out var tu) && tu is int tuv && tuv is >= 0 and <= 2) _acquisitionTimeUnitIndex = tuv;
            if (v.TryGetValue(KeyDefaultModel, out var m) && m is string mv) _defaultModel = mv;
            if (v.TryGetValue(KeyHighAccuracy, out var ha) && ha is bool hav) _highAccuracy = hav;
            if (v.TryGetValue(KeySimWaveplate, out var sw) && sw is bool swv) _simulateSourceWaveplate = swv;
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
            SettingsStore.Values[key] = value;
        }
        catch
        {
            // Ignore persistence failures.
        }
    }
}
