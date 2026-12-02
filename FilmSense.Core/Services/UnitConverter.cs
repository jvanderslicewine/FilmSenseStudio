using System;
using System.Globalization;

namespace FilmSenseStudio.Services;

/// <summary>
/// Display-only conversion + formatting layer. The app stores thickness/wavelength in nm,
/// length in mm, time in ms, and optical constants as n/k; this converts those canonical values
/// to the user's chosen display units and formats them with the configured number of decimal places.
/// </summary>
public static class UnitConverter
{
    private static UnitSettings S => UnitSettings.Current;

    // ---- Formatting -----------------------------------------------------

    public static string Format(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        return value.ToString("F" + S.Decimals, CultureInfo.InvariantCulture);
    }

    /// <summary>Results panel values: at least 3 decimal places (or the Options digit setting if higher).</summary>
    public static string FormatResultValue(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        int decimals = Math.Max(3, S.Decimals);
        return value.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Results panel ± error: round to the Options error significant-figure setting (default 3)
    /// and show only as many decimal places as needed to display them.
    /// </summary>
    public static string FormatResultError(double sigma)
    {
        if (double.IsNaN(sigma) || double.IsInfinity(sigma)) return "-";
        double abs = Math.Abs(sigma);
        if (abs == 0) return "0";

        int sig = S.ErrorSigFigs;
        int exp = (int)Math.Floor(Math.Log10(abs));         // place of the FIRST significant digit
        double scale = Math.Pow(10, exp - sig + 1);         // round in the LAST significant digit's place
        double rounded = Math.Round(abs / scale, MidpointRounding.AwayFromZero) * scale;
        // Round(9.996 → 10.00) can bump the magnitude up one order.
        if (rounded > 0 && (int)Math.Floor(Math.Log10(rounded)) > exp)
        {
            exp++;
            scale = Math.Pow(10, exp - sig + 1);
            rounded = Math.Round(abs / scale, MidpointRounding.AwayFromZero) * scale;
        }

        int decimals = Math.Max(0, sig - 1 - exp);
        return rounded.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    // ---- Thickness (canonical nm) ---------------------------------------

    public static string ThicknessSuffix => S.Thickness switch
    {
        ThicknessUnit.Angstrom => "\u00C5",
        ThicknessUnit.Micrometer => "\u00B5m",
        _ => "nm",
    };

    public static double ThicknessToDisplay(double nm) => S.Thickness switch
    {
        ThicknessUnit.Angstrom => nm * 10.0,
        ThicknessUnit.Micrometer => nm / 1000.0,
        _ => nm,
    };

    public static double ThicknessToCanonical(double display) => S.Thickness switch
    {
        ThicknessUnit.Angstrom => display / 10.0,
        ThicknessUnit.Micrometer => display * 1000.0,
        _ => display,
    };

    public static string FormatThickness(double nm) => $"{Format(ThicknessToDisplay(nm))} {ThicknessSuffix}";

    /// <summary>A layer's thickness on the model screen: to 0.01 nm (0.1 Å, 0.00001 µm), whatever the digits setting.</summary>
    public static string FormatLayerThickness(double nm)
    {
        double v = ThicknessToDisplay(nm);
        if (double.IsNaN(v) || double.IsInfinity(v)) return "-";
        string f = S.Thickness switch
        {
            ThicknessUnit.Angstrom => "F1",
            ThicknessUnit.Micrometer => "F5",
            _ => "F2",
        };
        return $"{v.ToString(f, CultureInfo.InvariantCulture)} {ThicknessSuffix}";
    }

    // ---- Substrate thickness (canonical nm; default mm — substrates are ~mm thick) ------

    public static string SubstrateThicknessSuffix => S.SubstrateThickness switch
    {
        SubstrateThicknessUnit.Micrometer => "µm",
        SubstrateThicknessUnit.Nanometer => "nm",
        _ => "mm",
    };

    public static double SubstrateThicknessToDisplay(double nm) => S.SubstrateThickness switch
    {
        SubstrateThicknessUnit.Micrometer => nm / 1000.0,
        SubstrateThicknessUnit.Nanometer => nm,
        _ => nm / 1_000_000.0,
    };

    public static double SubstrateThicknessToCanonical(double display) => S.SubstrateThickness switch
    {
        SubstrateThicknessUnit.Micrometer => display * 1000.0,
        SubstrateThicknessUnit.Nanometer => display,
        _ => display * 1_000_000.0,
    };

    public static string FormatSubstrateThickness(double nm) => $"{Format(SubstrateThicknessToDisplay(nm))} {SubstrateThicknessSuffix}";

    // ---- Wavelength (canonical nm) --------------------------------------

    /// <summary>Photon energy conversion constant: E(eV) = EvNm / lambda(nm).</summary>
    private const double EvNm = 1239.84193;

    public static string WavelengthSuffix => S.Wavelength switch
    {
        WavelengthUnit.Micrometer => "\u00B5m",
        WavelengthUnit.ElectronVolt => "eV",
        _ => "nm",
    };

    public static double WavelengthToDisplay(double nm) => S.Wavelength switch
    {
        WavelengthUnit.Micrometer => nm / 1000.0,
        WavelengthUnit.ElectronVolt => nm > 0 ? EvNm / nm : double.NaN,
        _ => nm,
    };

    public static double WavelengthToCanonical(double display) => S.Wavelength switch
    {
        WavelengthUnit.Micrometer => display * 1000.0,
        WavelengthUnit.ElectronVolt => display > 0 ? EvNm / display : double.NaN,
        _ => display,
    };

    public static double[] WavelengthArrayToDisplay(double[] nm)
    {
        if (S.Wavelength == WavelengthUnit.Nanometer) return nm;
        var outArr = new double[nm.Length];
        for (int i = 0; i < nm.Length; i++) outArr[i] = WavelengthToDisplay(nm[i]);
        return outArr;
    }

    public static string WavelengthAxisTitle => S.Wavelength == WavelengthUnit.ElectronVolt
        ? "Photon energy [eV]"
        : $"Wavelength [{WavelengthSuffix}]";

    // ---- Length (canonical mm) ------------------------------------------

    public static string LengthSuffix => S.Length == LengthUnit.Micrometer ? "\u00B5m" : "mm";

    public static double LengthToDisplay(double mm) => S.Length == LengthUnit.Micrometer ? mm * 1000.0 : mm;

    // ---- Time (canonical ms) --------------------------------------------

    public static string TimeSuffix => S.Time == TimeUnit.Second ? "s" : "ms";

    public static double TimeToDisplay(double ms) => S.Time == TimeUnit.Second ? ms / 1000.0 : ms;

    // ---- Optical properties (canonical n/k) -----------------------------

    public static bool UseE1E2 => S.Optical == OpticalPropertyMode.E1E2;

    public static string PrimaryOpticalLabel => UseE1E2 ? "e1" : "n";

    public static string SecondaryOpticalLabel => UseE1E2 ? "e2" : "k";

    /// <summary>Converts n/k arrays to the display representation (n/k or e1/e2).</summary>
    public static (double[] primary, double[] secondary) OpticalToDisplay(double[] n, double[] k)
    {
        if (!UseE1E2) return (n, k);

        int len = Math.Min(n.Length, k.Length);
        var e1 = new double[len];
        var e2 = new double[len];
        for (int i = 0; i < len; i++)
        {
            e1[i] = n[i] * n[i] - k[i] * k[i];
            e2[i] = 2.0 * n[i] * k[i];
        }

        return (e1, e2);
    }
}
