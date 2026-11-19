using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Full-fidelity JSON serialization of a single <see cref="IMaterialModel"/> (the "parameterized"
/// layer save). Serializing against the declared <see cref="IMaterialModel"/> type forces the root
/// $type to be written (TypeNameHandling.Auto), so any concrete material — Cauchy, Oscillator, B-Spline,
/// Uniaxial, EMA, etc. — round-trips through <see cref="Deserialize"/> / MaterialFileLoader.
/// </summary>
public static class MaterialSerializer
{
    private static readonly JsonSerializerSettings Settings = new()
    {
        TypeNameHandling = TypeNameHandling.Auto,
        Formatting = Formatting.Indented,
        SerializationBinder = new LegacyTypeBinder(),   // older saves name the oscillator container differently
    };

    public static string Serialize(IMaterialModel material)
        => JsonConvert.SerializeObject(material, typeof(IMaterialModel), Settings);

    public static IMaterialModel Deserialize(string json)
        => JsonConvert.DeserializeObject<IMaterialModel>(json, Settings);
}
