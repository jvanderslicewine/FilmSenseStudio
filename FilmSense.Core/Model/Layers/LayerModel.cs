#nullable disable
using System;
using System.ComponentModel;

namespace FilmSenseStudio.Model;

/// <summary>
/// One slab of the optical stack: a material and a (fittable) thickness. The color is a hex string ("#RRGGBB" or
/// "#AARRGGBB") so the model stays free of UI types; the views turn it into a brush.
/// </summary>
[Serializable]
public class LayerModel : INotifyPropertyChanged
{
    public LayerModel() { }

    public LayerModel(string name, int index, IMaterialModel material, Parameter thickness, string color, bool isSubstrate)
    {
        if (material == null) throw new ArgumentNullException(nameof(material));
        Name = name;
        Index = index;
        Material = material;
        Thickness = thickness ?? new Parameter("Thickness", 0.0, false, -1, 10000);
        LayerColor = color;
        IsSubstrate = isSubstrate;
    }

    // Property order is the JSON field order of saved models; keep it.
    public string Name { get; set; }

    public int Index { get; set; }

    public Parameter Thickness { get; set; }

    public string LayerColor { get; set; } = "#6E7681";

    public bool IsSubstrate { get; set; }

    public IMaterialModel Material { get; set; }

    /// <summary>The layer file an opened FS-1 model named but that could not be found (the layer then holds a
    /// placeholder material and shows red until one is chosen); null for every normal layer.</summary>
    public string MissingMaterial { get; set; }

    public event PropertyChangedEventHandler PropertyChanged;
}
