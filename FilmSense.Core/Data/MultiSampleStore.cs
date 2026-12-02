using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.Data;

/// <summary>
/// Manages multiple measurement datasets for Multi-Sample Analysis (MSA).
/// Each sample owns its own <see cref="EllipsometryData"/> and <see cref="ModelObject"/>.
/// Non-MSA parameters are kept synchronized across all sample models; MSA parameters hold
/// independent per-sample values.
/// </summary>
public class MultiSampleStore : INotifyPropertyChanged
{
    private ObservableCollection<SampleEntry> _samples = new();

    public ObservableCollection<SampleEntry> Samples
    {
        get => _samples;
        set { _samples = value; OnPropertyChanged(); }
    }

    private int _activeSampleIndex;

    public int ActiveSampleIndex
    {
        get => _activeSampleIndex;
        set { _activeSampleIndex = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveSample)); }
    }

    public SampleEntry? ActiveSample =>
        _activeSampleIndex >= 0 && _activeSampleIndex < _samples.Count
            ? _samples[_activeSampleIndex]
            : null;

    public int Count => _samples.Count;

    public void AddSample(EllipsometryData data, string fileName, ModelObject? model = null)
    {
        _samples.Add(new SampleEntry
        {
            DataType = SampleDataType.Ellipsometry,
            Data = data,
            FileName = fileName,
            Label = System.IO.Path.GetFileNameWithoutExtension(fileName),
            IsSelected = true,
            Model = model,
            Number = _samples.Count + 1,
        });

        if (_samples.Count == 1)
            ActiveSampleIndex = 0;

        OnPropertyChanged(nameof(Count));
    }

    /// <summary>Adds a reflectance/transmittance (intensity) sample to the store.</summary>
    public void AddIntensitySample(IntensityData data, string fileName, ModelObject? model = null)
    {
        _samples.Add(new SampleEntry
        {
            DataType = data.Kind == MeasurementKind.Transmission ? SampleDataType.Transmission : SampleDataType.Reflection,
            Intensity = data,
            FileName = fileName,
            Label = System.IO.Path.GetFileNameWithoutExtension(fileName),
            IsSelected = true,
            Model = model,
            Number = _samples.Count + 1,
        });

        if (_samples.Count == 1)
            ActiveSampleIndex = 0;

        OnPropertyChanged(nameof(Count));
    }

    /// <summary>Removes one sample and renumbers the rest so chips stay 1..N. The caller is
    /// responsible for active-sample handoff and cross-sample coupling fixups (see
    /// AnalysisSession.RemoveSample).</summary>
    public bool RemoveSample(SampleEntry sample)
    {
        int idx = _samples.IndexOf(sample);
        if (idx < 0) return false;

        _samples.RemoveAt(idx);
        for (int i = 0; i < _samples.Count; i++)
            _samples[i].Number = i + 1;

        if (_activeSampleIndex >= _samples.Count)
            _activeSampleIndex = _samples.Count > 0 ? _samples.Count - 1 : 0;

        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(ActiveSample));
        return true;
    }

    public void Clear()
    {
        _samples.Clear();
        _activeSampleIndex = 0;
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(ActiveSample));
    }

    /// <summary>Samples chosen for viewing/plotting (driven by the sample chips).</summary>
    public List<SampleEntry> GetSelectedSamples()
    {
        var selected = new List<SampleEntry>();
        foreach (var s in _samples)
            if (s.IsSelected) selected.Add(s);
        return selected;
    }

    /// <summary>
    /// Samples included in the combined fit/generation. Independent of the view chips: the model
    /// applies to every included dataset; only per-sample (MSA) parameters vary. Defaults to all.
    /// </summary>
    public List<SampleEntry> GetFitSamples()
    {
        var included = new List<SampleEntry>();
        foreach (var s in _samples)
            if (s.IncludeInFit) included.Add(s);
        return included.Count > 0 ? included : new List<SampleEntry>(_samples);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? p = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}

/// <summary>The kind of measurement a <see cref="SampleEntry"/> holds.</summary>
public enum SampleDataType
{
    Ellipsometry,
    Reflection,
    Transmission,
}

public class SampleEntry : INotifyPropertyChanged
{
    public SampleDataType DataType { get; set; } = SampleDataType.Ellipsometry;

    /// <summary>Ellipsometry data (when <see cref="DataType"/> is Ellipsometry).</summary>
    public EllipsometryData? Data { get; set; }

    /// <summary>Intensity (R/T) data (when <see cref="DataType"/> is Reflection or Transmission).</summary>
    public IntensityData? Intensity { get; set; }

    public string FileName { get; set; } = string.Empty;

    /// <summary>This sample's own model. Non-MSA params stay in sync with siblings; MSA params are independent.</summary>
    public ModelObject? Model { get; set; }

    /// <summary>The map point or dynamic time point this sample was made from (its index), or -1 for a dataset of its
    /// own. Deleting a point removes its sample and moves the later points' indices down.</summary>
    public int PointIndex { get; set; } = -1;

    /// <summary>True for reflectance/transmittance samples.</summary>
    public bool IsIntensity => DataType is SampleDataType.Reflection or SampleDataType.Transmission;

    private int _number;

    /// <summary>1-based position of this sample, shown on the sample chip ("2 · label") and used by
    /// the compact result names ("Amp1.2" = oscillator 1, sample 2). Maintained by the store.</summary>
    public int Number
    {
        get => _number;
        set { _number = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayLabel)); }
    }

    /// <summary>Chip text: the sample number + label ("2 · 25nm TiN si").</summary>
    public string DisplayLabel => Number > 0 ? $"{Number} · {Label}" : Label;

    private string _label = string.Empty;

    public string Label
    {
        get => _label;
        set { _label = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayLabel)); }
    }

    private bool _isSelected = true;

    /// <summary>Whether this sample is shown in the plots (driven by the sample chips).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    private bool _includeInFit = true;

    /// <summary>Whether this sample participates in the combined fit (default true). Independent of view selection.</summary>
    public bool IncludeInFit
    {
        get => _includeInFit;
        set { _includeInFit = value; OnPropertyChanged(); }
    }

    private double _fitWeightPercent = 100.0;

    /// <summary>
    /// Relative weight (percent) of this dataset in the combined (MSA) fit cost. Lets the user
    /// balance datasets with very different point counts (e.g. ~250 reflectance points vs ~8
    /// ellipsometry wavelengths). 100 = full weight; 0 = effectively excluded from the shared cost.
    /// </summary>
    public double FitWeightPercent
    {
        get => _fitWeightPercent;
        set
        {
            if (double.IsFinite(value)) _fitWeightPercent = value < 0 ? 0 : value;   // a cleared box (NaN) keeps the weight
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? p = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
