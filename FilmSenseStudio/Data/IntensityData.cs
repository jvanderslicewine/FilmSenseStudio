using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace FilmSenseStudio.Data;

/// <summary>What an <see cref="IntensityData"/> set measures.</summary>
public enum MeasurementKind
{
    Reflection,
    Transmission,
}

/// <summary>
/// A spectroscopic intensity measurement, reflectance R or transmittance T on a 0-1 scale (from Film Sense
/// transmission files or simulated data). <see cref="Values"/> holds one array per angle of incidence, each parallel to
/// <see cref="Wavelengths"/> (nm).
/// </summary>
public class IntensityData : INotifyPropertyChanged
{
    private List<double> _selectedAngles = new();

    // Property order is the field order of saved projects; keep it.
    public MeasurementKind Kind { get; set; } = MeasurementKind.Reflection;

    /// <summary>R or T per angle; for polarized data the p channel.</summary>
    public List<double[]> Values { get; set; } = new();

    /// <summary>The s channel of polarized data, parallel to <see cref="Values"/>; empty when unpolarized.</summary>
    public List<double[]> SValues { get; set; } = new();

    public bool IsPolarized => SValues.Count > 0;

    /// <summary>The channels hold amplitudes |r|, |t| (√ of the intensity).</summary>
    public bool IsAmplitude { get; set; }

    public string ChannelPLabel => Label("p");

    public string ChannelSLabel => Label("s");

    public double[] Wavelengths { get; set; } = Array.Empty<double>();

    /// <summary>LED lineshapes per wavelength (reflectance simulated with the FS-4/FS-8 presets): the model then
    /// averages R over each LED's spectrum the same way. Null for spectroscopic data.</summary>
    public List<LedLineshape>? LedLineshapes { get; set; }

    public List<double> AnglesOfIncidence { get; set; } = new();

    public DisplayedRange SelectedRange { get; set; } = new();

    public List<double> SelectedAngles
    {
        get => _selectedAngles;
        set
        {
            _selectedAngles = value ?? new List<double>();
            OnPropertyChanged(nameof(SelectedAngles));
        }
    }

    public string DisplayChannel => Kind == MeasurementKind.Transmission ? "T" : "R";

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>The R or T array at an angle index.</summary>
    public double[] GetData(int angleIndex) =>
        angleIndex >= 0 && angleIndex < Values.Count ? Values[angleIndex] : throw new ArgumentException($"No angle at index {angleIndex}.");

    // "Rp", "|ts|", ...: T or R, intensity or amplitude, polarization p or s
    private string Label(string pol)
    {
        bool t = Kind == MeasurementKind.Transmission;
        return IsAmplitude ? $"|{(t ? "t" : "r")}{pol}|" : $"{(t ? "T" : "R")}{pol}";
    }
}
