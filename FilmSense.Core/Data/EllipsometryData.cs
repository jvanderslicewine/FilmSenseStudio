using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace FilmSenseStudio.Data;

/// <summary>
/// A spectroscopic ellipsometry measurement. Each channel list holds one array per angle of incidence (parallel to
/// <see cref="AnglesOfIncidence"/>) — or, for dynamic data, one per time point — and each array runs parallel to
/// <see cref="Wavelengths"/> (nm).
/// </summary>
public class EllipsometryData : INotifyPropertyChanged
{
    private List<double> _selectedAngles = new();

    // Property order is the field order of saved projects; keep it.
    public List<double[]> Psi { get; set; } = new();
    public List<double[]> Delta { get; set; } = new();
    public List<double[]> N { get; set; } = new();
    public List<double[]> C { get; set; } = new();
    public List<double[]> S { get; set; } = new();

    /// <summary>Depolarization, 1 − P. Film Sense files and the Real Time stream carry P (the degree of polarization, the
    /// "DOP" channel), which the parsers store here as 1 − P: read DOP as 1 − this (<see cref="GetData"/> "dop").</summary>
    public List<double[]> Depolarization { get; set; } = new();

    /// <summary>
    /// False when the source carried only Psi: Delta, C, S and depolarization are then placeholders (zeros) and
    /// N = cos 2ψ is the only real channel; the optimizers fit only it.
    /// </summary>
    public bool HasDelta { get; set; } = true;

    /// <summary>
    /// Dynamic (time-series) data: each channel entry is one TIME POINT's spectrum instead of one angle, and this holds
    /// each point's time (s). Null for ordinary angle-resolved data.
    /// </summary>
    public double[]? DynamicTimes { get; set; }

    /// <summary>Per-wavelength intensity, one array per time point (dynamic data only).</summary>
    public List<double[]>? Intensity { get; set; }

    /// <summary>Scalar dynamic channels (AlignX, AlignY, AveInt, Temp, TempSrc) by name, each parallel to the time points.</summary>
    public Dictionary<string, double[]>? DynamicScalars { get; set; }

    /// <summary>Per-time-point model results (e.g. "Thick2(nm)", "Rate(nm/s)") by column name, parallel to the time
    /// points (NaN where the file leaves a cell empty).</summary>
    public Dictionary<string, double[]>? DynamicModelParams { get; set; }

    /// <summary>A dynamic time series: several time points sharing one angle.</summary>
    public bool IsDynamic => DynamicTimes is { Length: > 1 };

    /// <summary>LED spectral lineshape per wavelength; null or empty when unknown (not Film Sense data).</summary>
    public List<LedLineshape>? LedLineshapes { get; set; }

    /// <summary>Bundled reflectance accompanying this ellipsometry dataset (e.g. a map's intensity spectrum).
    /// View-only: shown as an extra channel, never fitted.</summary>
    public IntensityData? Reflectance { get; set; }

    /// <summary>Bundled transmittance accompanying this ellipsometry dataset. View-only: shown as an extra channel,
    /// never fitted.</summary>
    public IntensityData? Transmittance { get; set; }

    public double[] Wavelengths { get; set; } = Array.Empty<double>();

    public List<double> AnglesOfIncidence { get; set; } = new();

    public DisplayedRange SelectedRange { get; set; } = new();

    /// <summary>When the measurement was taken (the FS-1 "Date:" footer); null when the file doesn't say.</summary>
    public DateTime? CollectedDate { get; set; }

    public List<double> SelectedAngles
    {
        get => _selectedAngles;
        set
        {
            _selectedAngles = value ?? new List<double>();
            OnPropertyChanged(nameof(SelectedAngles));
        }
    }

    /// <summary>
    /// The instrument averaged the measurement's two zones (source polarizer at +45° and −45°: High accuracy). Null
    /// when the source doesn't say; the model then takes it as averaged. It only matters for a sample with in-plane
    /// anisotropy, whose N, C, S read differently in the two zones.
    /// </summary>
    public bool? ZoneAveraged { get; set; }

    /// <summary>The Mueller matrix measurement these N, C, S were reduced from (<see cref="MuellerData.ToEllipsometryData"/>);
    /// null for ordinary data. With it, a model set to Mueller matrix modeling is fitted to the measured matrix
    /// elements instead of N, C, S. Not saved with the data: a project saves the measurement itself.</summary>
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public MuellerData? Mueller { get; set; }

    /// <summary>Per wavelength of this data, its LED's index in <see cref="Mueller"/>.</summary>
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public int[]? MuellerLeds { get; set; }

    /// <summary>Model data only: per angle (parallel to the channel lists), the model's Mueller matrix at each wavelength
    /// (16 elements, row-major, normalized to m11) where the 4×4 model computed it. Null otherwise: the model's N, C, S
    /// and depolarization then say all there is (<see cref="MuellerData.IsotropicElement"/>). Not saved.</summary>
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public List<double[][]>? ModelMueller { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>Selects a measured angle; false when it isn't measured or is already selected.</summary>
    public bool AddSelectedAngle(double angle)
    {
        if (SelectedAngles.Contains(angle) || !AnglesOfIncidence.Contains(angle)) return false;
        SelectedAngles.Add(angle);
        OnPropertyChanged(nameof(SelectedAngles));
        return true;
    }

    public bool RemoveSelectedAngle(double angle)
    {
        if (!SelectedAngles.Remove(angle)) return false;
        OnPropertyChanged(nameof(SelectedAngles));
        return true;
    }

    /// <summary>Selects the measured angles among <paramref name="newAngles"/> (each once) and returns the rest.</summary>
    public List<double> SetSelectedAngles(IEnumerable<double> newAngles)
    {
        var accepted = new List<double>();
        var rejected = new List<double>();
        foreach (var a in newAngles ?? Enumerable.Empty<double>())
            (AnglesOfIncidence.Contains(a) && !accepted.Contains(a) ? accepted : rejected).Add(a);

        SelectedAngles = accepted;
        OnPropertyChanged(nameof(SelectedAngles));
        return rejected;
    }

    public void ClearSelectedAngles()
    {
        SelectedAngles.Clear();
        OnPropertyChanged(nameof(SelectedAngles));
    }

    /// <summary>One channel at an angle index: "psi", "delta", "n", "c", "s", "depolarization", or "dop" (degree of
    /// polarization, 1 − depolarization, as Film Sense files store it).</summary>
    public double[] GetData(string dataType, int angleIndex)
    {
        if (angleIndex < 0 || angleIndex >= AnglesOfIncidence.Count)
            throw new ArgumentException($"No angle at index {angleIndex}.");

        string channel = dataType.ToLowerInvariant();
        if (channel == "dop") return Array.ConvertAll(Depolarization[angleIndex], d => 1.0 - d);
        var series = channel switch
        {
            "psi" => Psi,
            "delta" => Delta,
            "n" => N,
            "c" => C,
            "s" => S,
            "depolarization" => Depolarization,
            _ => throw new ArgumentException($"Unknown data channel '{dataType}'."),
        };
        return series[angleIndex];
    }

    /// <summary>A channel restricted to <see cref="SelectedRange"/> (bounds inclusive).</summary>
    public (double[] wavelengths, double[] values) GetFilteredData(string dataType, int angleIndex)
    {
        var values = GetData(dataType, angleIndex);
        var w = new List<double>();
        var v = new List<double>();
        int count = Math.Min(Wavelengths.Length, values.Length);
        for (int i = 0; i < count; i++)
        {
            double wl = Wavelengths[i];
            if (!(wl >= SelectedRange.MinWavelength && wl <= SelectedRange.MaxWavelength)) continue;
            w.Add(wl);
            v.Add(values[i]);
        }
        return (w.ToArray(), v.ToArray());
    }

    /// <summary><see cref="GetFilteredData"/> for every selected angle, keyed by angle.</summary>
    public Dictionary<double, (double[] wavelengths, double[] values)> GetFilteredDataForSelectedAngles(string dataType)
    {
        var byAngle = new Dictionary<double, (double[] wavelengths, double[] values)>();
        foreach (var (angle, at) in SelectedAngles.Select(a => (a, AnglesOfIncidence.IndexOf(a))))
            if (at >= 0) byAngle[angle] = GetFilteredData(dataType, at);   // a repeated angle keeps the last
        return byAngle;
    }
}

/// <summary>The wavelength range shown and fitted.</summary>
public class DisplayedRange
{
    public double MinWavelength { get; set; }
    public double MaxWavelength { get; set; }

    /// <summary>Wavelengths (nm) inside the range that are still left out of the fit — the LEDs unticked in Data
    /// Info. Empty: every point in the range is fitted.</summary>
    public List<double> ExcludedWavelengths { get; set; } = new();

    /// <summary>Inside [Min, Max] and not excluded (within 0.01 nm).</summary>
    public bool Includes(double wavelength)
    {
        if (!(wavelength >= MinWavelength && wavelength <= MaxWavelength)) return false;
        foreach (var x in ExcludedWavelengths)
            if (Math.Abs(x - wavelength) < 0.01) return false;
        return true;
    }
}
