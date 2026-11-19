#nullable disable
using System;
using System.ComponentModel;

namespace FilmSenseStudio.Model;

/// <summary>One component of an <see cref="EMAModel"/>: void, another layer's index, or a material of its own.</summary>
[Serializable]
public sealed class EMAConstituent : INotifyPropertyChanged
{
    private Parameter _fraction = new("f", 0.5, fit: false, min: 0.0, max: 1.0);

    public event PropertyChangedEventHandler PropertyChanged;

    // Property order is the JSON field order of saved models; keep it.
    /// <summary>Volume fraction (a fittable Parameter): 0-1, or percent when its Max is above 1.5.</summary>
    // Replace: reading a saved model creates the parameter from the file (with its saved name, "%Mat2"), instead of
    // filling in the default one ("f": the name has no setter, so it was lost on every load).
    [Newtonsoft.Json.JsonProperty(ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace)]
    public Parameter Fraction
    {
        get => _fraction;
        set
        {
            _fraction = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Fraction)));
        }
    }

    /// <summary>Vacuum (ε = 1).</summary>
    public bool IsVoid { get; set; } = false;

    /// <summary>Layer whose N(λ) this constituent uses; -1 when unused.</summary>
    public int CoupledLayerIndex { get; set; } = -1;

    /// <summary>The constituent's own material when it is neither void nor coupled.</summary>
    public IMaterialModel Material { get; set; } = null;

    /// <summary>Name shown in the layer stack for <see cref="Material"/> (e.g. "Al" for Al.nk); null shows the
    /// material kind.</summary>
    public string DisplayLabel { get; set; } = null;
}
