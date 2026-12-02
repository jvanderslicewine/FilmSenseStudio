using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace FilmSenseStudio.Model;

/// <summary>
/// Maps the "$type" tags of saved models, materials and projects to the engine's classes. Every JsonSerializerSettings
/// that reads or writes a model or material registers it (ModelSerializer, MaterialSerializer,
/// AnalysisSession.ModelJsonSettings, the oscillator editor's clipboard).
/// <list type="bullet">
/// <item>Assembly name: files name the engine's classes with the assembly "FilmSenseStudio" (where they lived before
/// the engine moved into the FilmSense.Core library). Reading resolves that name to the engine; writing keeps it, so
/// new files are unchanged and older versions of the app can still open them.</item>
/// <item>Older class names: an older "...OscModel" / "...OscParameters" class of the model namespace resolves to
/// <see cref="OscillatorModel"/> / <see cref="OscillatorParameters"/>. Writing always uses the current names.</item>
/// <item>Only model types: a tag may name only the engine's model classes (namespace FilmSenseStudio.Model and below),
/// primitives, strings, decimals and enums, and arrays, Lists, Dictionaries and HashSets of these. Anything else (a
/// settings class named in a crafted file, say) is refused before it is created.</item>
/// </list>
/// </summary>
public sealed class LegacyTypeBinder : DefaultSerializationBinder
{
    private const string SavedAssembly = "FilmSenseStudio";
    private const string ModelNamespace = "FilmSenseStudio.Model";
    private static readonly Assembly Engine = typeof(LegacyTypeBinder).Assembly;
    private static readonly string EngineAssembly = Engine.GetName().Name!;

    private static readonly Regex OldModel = new(@"FilmSenseStudio\.Model\.\w*OscModel\b", RegexOptions.CultureInvariant);
    private static readonly Regex OldParameters = new(@"FilmSenseStudio\.Model\.\w*OscParameters\b", RegexOptions.CultureInvariant);

    // A generic argument "[Some.Type, FilmSenseStudio]" (any extra ", Version=..." details included).
    private static readonly Regex SavedArgument = new(@"\[(?<type>[^\[\],]+), FilmSenseStudio(?<details>(, [^\[\],]+)*)\]",
        RegexOptions.CultureInvariant);

    public override Type BindToType(string? assemblyName, string typeName)
    {
        if (typeName != null)
        {
            typeName = OldModel.Replace(typeName, "FilmSenseStudio.Model." + nameof(OscillatorModel));
            typeName = OldParameters.Replace(typeName, "FilmSenseStudio.Model." + nameof(OscillatorParameters));

            if (EngineAssembly != SavedAssembly)
            {
                typeName = SavedArgument.Replace(typeName, m => Engine.GetType(m.Groups["type"].Value) != null
                    ? $"[{m.Groups["type"].Value}, {EngineAssembly}]"
                    : m.Value);
                if (assemblyName == SavedAssembly && Engine.GetType(typeName) != null)
                    assemblyName = EngineAssembly;
            }
        }
        var type = base.BindToType(assemblyName, typeName!);
        if (type != null && !IsModelType(type))   // null (not found) is reported by the reader
            throw new JsonSerializationException($"Type '{type}' is not allowed in a model file.");
        return type!;
    }

    // The base binder resolves generic arguments itself, not through this override, so the resolved type is checked,
    // its generic arguments and array elements included.
    private static bool IsModelType(Type t)
    {
        if (t.HasElementType) return t.IsArray && IsModelType(t.GetElementType()!);   // arrays, never pointers or references
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            return (def == typeof(List<>) || def == typeof(Dictionary<,>) || def == typeof(HashSet<>))
                && Array.TrueForAll(t.GetGenericArguments(), IsModelType);
        }
        if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal)) return true;
        return t.Assembly == Engine && t.Namespace is { } ns
            && (ns == ModelNamespace || ns.StartsWith(ModelNamespace + ".", StringComparison.Ordinal));
    }

    public override void BindToName(Type serializedType, out string? assemblyName, out string? typeName)
    {
        base.BindToName(serializedType, out assemblyName, out typeName);
        if (EngineAssembly == SavedAssembly) return;
        if (serializedType.Assembly == Engine) assemblyName = SavedAssembly;
        if (typeName != null) typeName = typeName.Replace($", {EngineAssembly},", $", {SavedAssembly},");
    }
}
