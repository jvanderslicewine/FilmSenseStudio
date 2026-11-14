using System;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Serialization;

namespace FilmSenseStudio.Model;

/// <summary>
/// Reads files saved before the oscillator container classes got their current names: an older "…OscModel" /
/// "…OscParameters" class of the model namespace in a "$type" tag resolves to <see cref="OscillatorModel"/> /
/// <see cref="OscillatorParameters"/>. Writing always uses the current names. Every JsonSerializerSettings that reads
/// a model or material registers it (ModelSerializer, MaterialSerializer, AnalysisSession.ModelJsonSettings).
/// </summary>
public sealed class LegacyTypeBinder : DefaultSerializationBinder
{
    private static readonly Regex OldModel = new(@"FilmSenseStudio\.Model\.\w*OscModel\b", RegexOptions.CultureInvariant);
    private static readonly Regex OldParameters = new(@"FilmSenseStudio\.Model\.\w*OscParameters\b", RegexOptions.CultureInvariant);

    public override Type BindToType(string assemblyName, string typeName)
    {
        if (typeName != null)
        {
            typeName = OldModel.Replace(typeName, "FilmSenseStudio.Model." + nameof(OscillatorModel));
            typeName = OldParameters.Replace(typeName, "FilmSenseStudio.Model." + nameof(OscillatorParameters));
        }
        return base.BindToType(assemblyName, typeName);
    }
}
