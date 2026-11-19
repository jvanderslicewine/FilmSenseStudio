#nullable disable
using System.Collections.Generic;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>An n, k table: parallel lists of wavelength (nm), n and k.</summary>
public sealed class TabulatedParameters : BaseLayerParameters
{
    // Property order is the JSON field order of saved models; keep it.
    public List<double> Wavelengths { get; set; } = new();
    public List<double> N { get; set; } = new();
    public List<double> K { get; set; } = new();
    public string Units { get; set; } = "nm";

    [JsonIgnore]
    public override string DisplayName => $"Tabulated: {Wavelengths.Count} points ({Units})";
}
