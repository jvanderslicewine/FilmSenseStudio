using System;
using Windows.Storage;

namespace FilmSenseStudio.Services;

public enum ThicknessUnit { Nanometer, Angstrom, Micrometer }

/// <summary>Display unit for the substrate (bulk) thickness, shown separately from thin films (which are nm-scale). Default mm.</summary>
public enum SubstrateThicknessUnit { Millimeter, Micrometer, Nanometer }

public enum WavelengthUnit { Nanometer, Micrometer, ElectronVolt }

public enum OpticalPropertyMode { NK, E1E2 }

public enum LengthUnit { Millimeter, Micrometer }

public enum TimeUnit { Millisecond, Second }

/// <summary>
/// User display preferences. The app computes everything in canonical units (thickness/wavelength
/// in nm, length in mm, time in ms, optical constants as n/k); these settings drive a display-only
/// conversion + formatting layer (see <see cref="UnitConverter"/>). Persisted to local settings.
/// </summary>
public sealed class UnitSettings
{
    public static UnitSettings Current { get; } = new();

    private const string KeyDecimals = "Display.Decimals";
    private const string KeyErrorSigFigs = "Display.ErrorSigFigs";
    private const string KeyThickness = "Units.Thickness";
    private const string KeySubstrateThickness = "Units.SubstrateThickness";
    private const string KeyWavelength = "Units.Wavelength";
    private const string KeyOptical = "Units.Optical";
    private const string KeyLength = "Units.Length";
    private const string KeyTime = "Units.Time";

    private int _decimals = 3;
    private int _errorSigFigs = 3;
    private ThicknessUnit _thickness = ThicknessUnit.Nanometer;
    private SubstrateThicknessUnit _substrateThickness = SubstrateThicknessUnit.Millimeter;
    private WavelengthUnit _wavelength = WavelengthUnit.Nanometer;
    private OpticalPropertyMode _optical = OpticalPropertyMode.NK;
    private LengthUnit _length = LengthUnit.Millimeter;
    private TimeUnit _time = TimeUnit.Millisecond;

    private UnitSettings() => Load();

    /// <summary>Raised whenever any display setting changes (UI should re-render).</summary>
    public event EventHandler? Changed;

    public int Decimals
    {
        get => _decimals;
        set => SetValue(ref _decimals, Math.Clamp(value, 0, 8), KeyDecimals);
    }

    /// <summary>Significant figures shown for the Results panel ± error (1–6, default 3).</summary>
    public int ErrorSigFigs
    {
        get => _errorSigFigs;
        set => SetValue(ref _errorSigFigs, Math.Clamp(value, 1, 6), KeyErrorSigFigs);
    }

    public ThicknessUnit Thickness
    {
        get => _thickness;
        set => SetValue(ref _thickness, value, KeyThickness);
    }

    /// <summary>Display unit for the substrate bulk thickness (default mm), independent of the film thickness unit.</summary>
    public SubstrateThicknessUnit SubstrateThickness
    {
        get => _substrateThickness;
        set => SetValue(ref _substrateThickness, value, KeySubstrateThickness);
    }

    public WavelengthUnit Wavelength
    {
        get => _wavelength;
        set => SetValue(ref _wavelength, value, KeyWavelength);
    }

    public OpticalPropertyMode Optical
    {
        get => _optical;
        set => SetValue(ref _optical, value, KeyOptical);
    }

    public LengthUnit Length
    {
        get => _length;
        set => SetValue(ref _length, value, KeyLength);
    }

    public TimeUnit Time
    {
        get => _time;
        set => SetValue(ref _time, value, KeyTime);
    }

    private void SetValue<T>(ref T field, T value, string key)
    {
        if (Equals(field, value)) return;
        field = value;
        TryPersist(key, value as object);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Load()
    {
        try
        {
            var v = ApplicationData.Current.LocalSettings.Values;
            if (v.TryGetValue(KeyDecimals, out var d) && d is int di) _decimals = Math.Clamp(di, 0, 8);
            if (v.TryGetValue(KeyErrorSigFigs, out var ef) && ef is int efi) _errorSigFigs = Math.Clamp(efi, 1, 6);
            if (v.TryGetValue(KeyThickness, out var t) && t is string ts && Enum.TryParse<ThicknessUnit>(ts, out var tv)) _thickness = tv;
            if (v.TryGetValue(KeySubstrateThickness, out var st) && st is string sts && Enum.TryParse<SubstrateThicknessUnit>(sts, out var stv)) _substrateThickness = stv;
            if (v.TryGetValue(KeyWavelength, out var w) && w is string ws && Enum.TryParse<WavelengthUnit>(ws, out var wv)) _wavelength = wv;
            if (v.TryGetValue(KeyOptical, out var o) && o is string os && Enum.TryParse<OpticalPropertyMode>(os, out var ov)) _optical = ov;
            if (v.TryGetValue(KeyLength, out var l) && l is string ls && Enum.TryParse<LengthUnit>(ls, out var lv)) _length = lv;
            if (v.TryGetValue(KeyTime, out var tm) && tm is string tms && Enum.TryParse<TimeUnit>(tms, out var tmv)) _time = tmv;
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
            ApplicationData.Current.LocalSettings.Values[key] = value is Enum ? value.ToString() : value;
        }
        catch
        {
            // Ignore persistence failures.
        }
    }
}
