using System.IO;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>Reads and writes a <see cref="ModelObject"/> as JSON; materials and oscillators keep their concrete
/// types through "$type" tags.</summary>
public static class ModelSerializer
{
    private static JsonSerializerSettings NewSettings() => new()
    {
        TypeNameHandling = TypeNameHandling.Auto,
        Formatting = Formatting.Indented,
        SerializationBinder = new LegacyTypeBinder(),
    };

    private static readonly JsonSerializerSettings Json = NewSettings();

    public static void Save(ModelObject model, string path) => File.WriteAllText(path, JsonConvert.SerializeObject(model, Json));

    public static ModelObject Load(string path)
    {
        var model = JsonConvert.DeserializeObject<ModelObject>(File.ReadAllText(path), Json)!;
        // older builds could save a roughness layer bonded to the wrong partner; it always belongs to the layer below
        model?.AnchorRoughnessToLayerBelow();
        return model;
    }
}
