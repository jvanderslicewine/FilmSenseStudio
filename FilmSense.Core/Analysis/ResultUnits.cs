#nullable enable
using System;
using System.Text.RegularExpressions;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Analysis;

/// <summary>Display conversion of a fit-result value by its key: thicknesses ("Thickness.Layer{i}" or
/// "Thickness.Backside{i}", optionally with a " [sample]" suffix) are fit in nm and shown in the Options thickness unit
/// (the substrate in its own bulk-thickness unit, like the layer editor); anything else passes through unitless.</summary>
public static class ResultUnits
{
    private static readonly Regex Thickness = new(@"^Thickness\.(?<k>Layer|Backside)(?<i>\d+)(\s\[.*\])?$");

    public static (Func<double, double> ToDisplay, string Unit) For(string name, ModelObject? model)
    {
        var m = Thickness.Match(name ?? string.Empty);
        if (!m.Success) return (v => v, string.Empty);
        var layers = model?.Layers;
        bool substrate = m.Groups["k"].Value == "Layer" && layers != null
            && int.TryParse(m.Groups["i"].Value, out int li) && li >= 0 && li < layers.Count && layers[li].IsSubstrate;
        return substrate
            ? (UnitConverter.SubstrateThicknessToDisplay, UnitConverter.SubstrateThicknessSuffix)
            : (UnitConverter.ThicknessToDisplay, UnitConverter.ThicknessSuffix);
    }
}
