#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>Parameters of <see cref="EMAModel"/>: its constituents and the Bruggeman depolarization factor.</summary>
[Serializable]
public sealed class EMAParameters : BaseLayerParameters
{
    // Property order is the JSON field order of saved models; keep it.
    public List<EMAConstituent> Constituents { get; } = new List<EMAConstituent>();

    /// <summary>Fixed depolarization factor (1/3: spherical inclusions); used when <see cref="Depol"/> is null.</summary>
    [JsonProperty]
    public double Depolarization { get; set; } = 1.0 / 3.0;

    /// <summary>Fittable depolarization factor (0-1) of a user-built film EMA; null for the roughness EMA and in files
    /// written before it existed.</summary>
    [JsonProperty]
    public Parameter Depol { get; set; }

    [JsonIgnore]
    public double EffectiveDepolarization => Depol?.Value ?? Depolarization;

    public override string DisplayName => $"EMA: {Constituents.Count} constituent(s)";

    /// <summary>Two or three constituents; three explicit fractions must add up to 1 (with two, the first is
    /// derived as 1 − f₂ when the optics are computed).</summary>
    public void Validate()
    {
        int count = Constituents.Count;
        if (count < 2 || count > 3)
            throw new InvalidOperationException("EMA supports 2-3 constituents.");
        if (count != 3) return;

        double sum = Constituents.Sum(c => c.Fraction?.Value ?? 0.0);
        if (Math.Abs(sum - 1.0) > 1e-6)
            throw new InvalidOperationException($"EMA fractions must sum to 1. Current sum = {sum}.");
    }
}
