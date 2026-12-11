using FilmSense.Sdk.Graphics;
using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.Sdk;

/// <summary>
/// One model parameter. <see cref="Key"/> is the model-wide name used to read or set it (<c>Thickness.Layer1</c>,
/// <c>A.Layer1</c>, <c>Amp.Osc0.Layer2</c>, <c>NonUniformityPct</c>); <see cref="Name"/> is the name FS Studio shows;
/// <see cref="Layer"/> is the layer number (null for a model-wide parameter such as the angle offset).
/// </summary>
public sealed record ModelParameter(string Key, string Name, double Value, bool Fit, double Min, double Max, string Unit, int? Layer);

/// <summary>The look a model picture is drawn in (<see cref="FilmModel.ToSvg(DiagramTheme, int)"/>): FS Studio's
/// model view on its light theme or on its dark theme.</summary>
public enum DiagramTheme
{
    /// <summary>Dark text on light cards: for a page, a slide or print. What FS Studio's Copy Model Image gives, and
    /// the default.</summary>
    Light,

    /// <summary>Light text on dark gray cards, as FS Studio shows a model when it starts.</summary>
    Dark,
}

/// <summary>
/// An optical model: a substrate, the films on it (and on its back), and model-wide options. Build one layer by layer
/// (<see cref="Create(Material)"/>, <see cref="AddLayer"/>, <see cref="AddRoughness"/>), start from a ready-made one
/// (<see cref="Prebuilt"/>), or open an FS Studio model file (<see cref="Load"/>).
/// <code>
/// var model = FilmModel.Create("Si");
/// model.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5, fitThickness: false);
/// model.AddLayer(Material.Cauchy(1.9, 0.01), 100);
/// model.AddRoughness(2);
/// model.SaveDiagram("model.svg");      // FS Studio's model stack picture
/// </code>
/// </summary>
public sealed class FilmModel
{
    internal ModelObject Model { get; private set; }

    /// <summary>
    /// Makes this model a copy of <paramref name="other"/> (for example the AI fit's result), keeping this object, so
    /// everything holding it (a model builder, your code) sees the new model; raises <see cref="Changed"/>. Layer handles
    /// taken before refer to the old layers.
    /// </summary>
    public void ReplaceWith(FilmModel other)
    {
        Model = ModelClone.DeepClone(other.Model)!;
        NotifyChanged();
    }

    internal FilmModel(ModelObject model)
    {
        Model = model;
        Options = new ModelOptions(this);
    }

    /// <summary>
    /// Raised after every change made through the SDK: layers added, removed or moved, a value or fit flag set, an
    /// option switched, a fit finished. A user interface showing the model (such as the SDK's model builder) redraws on
    /// it. Raised on the thread that made the change.
    /// </summary>
    public event EventHandler? Changed;

    internal void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    // ---- making a model ---------------------------------------------------------------------------------------------

    /// <summary>A new model holding just the substrate.</summary>
    public static FilmModel Create(Material substrate)
    {
        Guard.Enter();
        var m = new ModelObject();
        m.Layers.Add(LayerFactory.CreateSubstrate(substrate.Copy(), substrate.Name));
        LayerFactory.RecalculateLayerIndices(m);
        return new FilmModel(m);
    }

    /// <summary>A new model on a library substrate (<c>"Si"</c>, <c>"Glass"</c>, …; see <see cref="Material.Library"/>).</summary>
    public static FilmModel Create(string librarySubstrate) => Create(Material.Library(librarySubstrate));

    /// <summary>The ready-made starting models (a single film on silicon), as in FS Studio's model button:
    /// "Cauchy on Si", "Native Oxide on Si", "Thermal Oxide on Si", "Tauc-Lorentz on Si". The silicon and the
    /// oxides are Herzinger's; the thermal oxide sits on his 1 nm interface layer (fixed), so that model has
    /// two layers.</summary>
    public static IReadOnlyList<string> PrebuiltNames
    {
        get
        {
            Guard.Enter();
            return PrebuiltModels.Names;
        }
    }

    /// <summary>A new copy of the ready-made model <paramref name="name"/> (see <see cref="PrebuiltNames"/>); the
    /// film thickness (and the film's dispersion, where it has one) is set to fit.</summary>
    public static FilmModel Prebuilt(string name)
    {
        Guard.Enter();
        return new(PrebuiltModels.Build(name));
    }

    /// <summary>
    /// Opens a model file: FS Studio's (.mod, also saved by <see cref="Save"/>) or the FS-1 software's, which is
    /// converted as FS Studio converts it. An FS-1 layer file that is not found becomes a placeholder layer (its
    /// <see cref="ModelLayer.MissingMaterialFile"/> says which); <see cref="ImportNotes"/> lists settings converted with
    /// a different meaning.
    /// </summary>
    public static FilmModel Load(string path)
    {
        Guard.Enter();
        if (!File.Exists(path)) throw new FileNotFoundException("The model file was not found.", path);
        if (FsModelFile.IsFsModel(path))
        {
            var import = FsModelImporter.Import(path, MaterialLibrary.SearchFolders);
            return new(import.Model) { ImportNotes = import.Notes.ToList() };
        }
        return new(ModelSerializer.Load(path));
    }

    /// <summary>For a model opened from an FS-1 model file: notes on settings converted with a different meaning or
    /// not converted (empty otherwise).</summary>
    public IReadOnlyList<string> ImportNotes { get; private init; } = Array.Empty<string>();

    /// <summary>A model from <see cref="ToJson"/> text.</summary>
    public static FilmModel FromJson(string json)
    {
        Guard.Enter();
        var model = JsonConvert.DeserializeObject<ModelObject>(json, ModelJson) ?? throw new InvalidDataException("Not a model.");
        model.AnchorRoughnessToLayerBelow();   // a roughness layer always mixes the layer below it
        return new(model);
    }

    /// <summary>An independent copy.</summary>
    public FilmModel Clone() => new(ModelClone.DeepClone(Model)!);

    // ---- layers -----------------------------------------------------------------------------------------------------

    /// <summary>The front layers, substrate first (index = layer number): the substrate, the films upward, then the
    /// roughness layer if there is one.</summary>
    public IReadOnlyList<ModelLayer> Layers => Model.Layers.Select(l => new ModelLayer(this, l)).ToList();

    /// <summary>The films on the back of the substrate, from the substrate outward (layers −1, −2, …). They count only
    /// while <see cref="ModelOptions.BacksideReflection"/> is on.</summary>
    public IReadOnlyList<ModelLayer> BacksideLayers => Model.BacksideLayers.Select(l => new ModelLayer(this, l)).ToList();

    /// <summary>The layer with this number: 0 the substrate, 1, 2, … the films upward, −1, −2, … the backside films.</summary>
    public ModelLayer Layer(int number)
    {
        int sub = Math.Max(0, Model.Layers.FindIndex(l => l.IsSubstrate));
        if (number >= 0 && sub + number < Model.Layers.Count) return new ModelLayer(this, Model.Layers[sub + number]);
        if (number < 0 && -number <= Model.BacksideLayers.Count) return new ModelLayer(this, Model.BacksideLayers[-number - 1]);
        throw new ArgumentOutOfRangeException(nameof(number), $"The model has no layer {number}.");
    }

    /// <summary>The substrate.</summary>
    public ModelLayer Substrate => Layer(0);

    /// <summary>The roughness layer, or null.</summary>
    public ModelLayer? Roughness => Model.Layers.FirstOrDefault(IsRoughnessLayer) is { } r ? new ModelLayer(this, r) : null;

    /// <summary>Replaces the substrate's material.</summary>
    public FilmModel SetSubstrate(Material material)
    {
        Substrate.SetMaterial(material);
        return this;
    }

    /// <summary>Adds a film on top of the stack (under the roughness layer, if there is one).</summary>
    /// <param name="material">The film's material.</param>
    /// <param name="thicknessNm">Its thickness, in nm.</param>
    /// <param name="fitThickness">Whether the fit varies the thickness.</param>
    public ModelLayer AddLayer(Material material, double thicknessNm, bool fitThickness = true)
    {
        int top = Model.Layers.FindIndex(IsRoughnessLayer);
        return InsertAt(top >= 0 ? top : Model.Layers.Count, material, thicknessNm, fitThickness);
    }

    /// <summary>Inserts a film so that it becomes layer <paramref name="number"/> (1 = directly on the substrate); the
    /// films above move up one.</summary>
    public ModelLayer InsertLayer(int number, Material material, double thicknessNm, bool fitThickness = true)
    {
        int sub = Math.Max(0, Model.Layers.FindIndex(l => l.IsSubstrate));
        int top = Model.Layers.FindIndex(IsRoughnessLayer);
        int max = top >= 0 ? top : Model.Layers.Count;
        if (number < 1 || sub + number > max)
            throw new ArgumentOutOfRangeException(nameof(number), $"A film can be inserted as layer 1 to {max - sub}.");
        return InsertAt(sub + number, material, thicknessNm, fitThickness);
    }

    /// <summary>Removes layer <paramref name="number"/> (a film, the roughness, or a backside film; not the substrate).</summary>
    public FilmModel RemoveLayer(int number)
    {
        var layer = Layer(number);
        if (layer.IsSubstrate) throw new InvalidOperationException("The substrate can't be removed; replace it with SetSubstrate.");
        if (layer.IsRoughness) return RemoveRoughness();
        if (!Model.Layers.Remove(layer.Layer)) Model.BacksideLayers.Remove(layer.Layer);
        LayerFactory.RecalculateLayerIndices(Model);
        NotifyChanged();
        return this;
    }

    /// <summary>Moves film <paramref name="number"/> so that it becomes layer <paramref name="toNumber"/> (films only;
    /// the substrate and the roughness stay where they are).</summary>
    public FilmModel MoveLayer(int number, int toNumber)
    {
        var layer = Layer(number);
        if (layer.IsSubstrate || layer.IsRoughness || layer.IsBackside)
            throw new InvalidOperationException("Only a film on the front of the substrate can be moved.");
        int sub = Math.Max(0, Model.Layers.FindIndex(l => l.IsSubstrate));
        int top = Model.Layers.FindIndex(IsRoughnessLayer);
        int films = (top >= 0 ? top : Model.Layers.Count) - sub - 1;
        if (toNumber < 1 || toNumber > films) throw new ArgumentOutOfRangeException(nameof(toNumber), $"Films are layers 1 to {films}.");
        if (toNumber == number) return this;
        Model.Layers.Remove(layer.Layer);
        Model.Layers.Insert(sub + toNumber, layer.Layer);
        LayerFactory.RecalculateLayerIndices(Model);
        NotifyChanged();
        return this;
    }

    /// <summary>
    /// Adds surface roughness: a top layer that mixes the layer below it 50/50 with void (Bruggeman), FS Studio's
    /// roughness layer. Its thickness is fitted when <paramref name="fit"/>. With a roughness layer already there, sets
    /// its thickness.
    /// </summary>
    public ModelLayer AddRoughness(double thicknessNm = 2.0, bool fit = true)
    {
        LayerFactory.AddRoughness(Model, thicknessNm);
        var r = Roughness!;
        r.Layer.Thickness.Value = thicknessNm;
        r.Layer.Thickness.Fit = fit;
        NotifyChanged();
        return r;
    }

    /// <summary>Removes the roughness layer.</summary>
    public FilmModel RemoveRoughness()
    {
        LayerFactory.RemoveRoughness(Model);
        NotifyChanged();
        return this;
    }

    /// <summary>
    /// Adds a film on the back of the substrate (outermost), and switches on backside reflection, which backside films
    /// need. Example: an anti-reflection coat on the back of a glass slide.
    /// </summary>
    public ModelLayer AddBacksideLayer(Material material, double thicknessNm, bool fitThickness = false)
    {
        var layer = LayerFactory.CreateFilm(material.Copy(), Model.BacksideLayers.Count, material.Name, thicknessNm);
        layer.Thickness.Fit = fitThickness;
        Model.BacksideLayers.Add(layer);
        Model.IncludeBacksideReflection = true;
        LayerFactory.RecalculateLayerIndices(Model);
        NotifyChanged();
        return new ModelLayer(this, layer);
    }

    // ---- options and parameters -------------------------------------------------------------------------------------

    /// <summary>Model-wide options: thickness non-uniformity, angle spread, backside reflection, and others.</summary>
    public ModelOptions Options { get; }

    /// <summary>Every parameter of the model, by model-wide key.</summary>
    public IReadOnlyList<ModelParameter> Parameters =>
        Optimize.CollectAllParamsForModel(Model).Values.Select(p => ToRecord(Model, p)).ToList();

    /// <summary>The parameters the fit varies.</summary>
    public IReadOnlyList<ModelParameter> FittedParameters => Parameters.Where(p => p.Fit).ToList();

    /// <summary>One parameter, by model-wide key (see <see cref="Parameters"/>).</summary>
    public ModelParameter Parameter(string key) => ToRecord(Model, Find(key));

    /// <summary>Sets a parameter's value and, optionally, whether the fit varies it.</summary>
    public void SetParameter(string key, double value, bool? fit = null)
    {
        var p = Find(key).Ref;
        p.Value = value;
        if (fit is { } f) p.Fit = f;
        NotifyChanged();
    }

    /// <summary>Sets a parameter's fit range (the fit keeps it within <paramref name="min"/>..<paramref name="max"/>).</summary>
    public void SetParameterRange(string key, double min, double max)
    {
        if (!(min < max)) throw new ArgumentException("min must be below max.");
        var p = Find(key).Ref;
        p.Min = min;
        p.Max = max;
        NotifyChanged();
    }

    // ---- the model as a picture, text and file ----------------------------------------------------------------------

    /// <summary>
    /// FS Studio's picture of the model as SVG (what the app's Copy Model Image gives), in the look of the app's model
    /// view on its light theme: a card per layer, top first, with its colour strip, name, kind and thickness and its
    /// parameters under them, then a card for each model option that is on (but for the LED bandwidth correction). A
    /// red star marks each fitted value. The picture has no background: around and between the cards it is clear, so
    /// it sits on a white page and on a dark slide alike. Text is drawn as outlines, so the picture looks the same
    /// everywhere. <paramref name="significantDigits"/>: 0 (the default) writes values as the model view does (five
    /// significant figures, a thickness to 0.01 nm); a number rounds every value to that many significant digits
    /// instead.
    /// </summary>
    public string ToSvg(int significantDigits = 0) => ToSvg(DiagramTheme.Light, significantDigits);

    /// <summary>The picture of <see cref="ToSvg(int)"/> in the look given: light cards (the default), or the dark
    /// cards of the app as it starts.</summary>
    public string ToSvg(DiagramTheme theme, int significantDigits = 0) =>
        ModelDiagram.Svg(Model, theme, significantDigits > 0 ? significantDigits : null);

    /// <summary>Saves <see cref="ToSvg(int)"/> to a file (.svg).</summary>
    public void SaveDiagram(string path, int significantDigits = 0) => SaveDiagram(path, DiagramTheme.Light, significantDigits);

    /// <summary>Saves <see cref="ToSvg(DiagramTheme, int)"/> to a file (.svg).</summary>
    public void SaveDiagram(string path, DiagramTheme theme, int significantDigits = 0)
    {
        Guard.Enter();
        File.WriteAllText(path, ToSvg(theme, significantDigits));
    }

    /// <summary>The model as text, top layer first, fitted values marked with *.</summary>
    public string Describe(int significantDigits = 4) => ModelDiagram.Text(Model, significantDigits);

    public override string ToString() => Describe();

    /// <summary>Saves the model in FS Studio's model-file format (.mod), stamped "Powered by Film Sense".</summary>
    public void Save(string path)
    {
        Guard.Enter();
        File.WriteAllText(path, ToJson());
    }

    /// <summary>
    /// Saves the model as an FS-1 software model file ("Film_Sense_Model", the instrument's own software), as FS
    /// Studio's export does: materials with an FS-1 layer type keep their parameters and fit setup, any other material
    /// becomes a fixed n,k table, and the layer files the model needs are written next to it. Returns notes on what
    /// could not be written exactly (empty when everything carried over). Stamped "Powered by Film Sense" on a line
    /// after the model.
    /// </summary>
    public IReadOnlyList<string> SaveFs1(string path)
    {
        Guard.Enter();
        string folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var export = FsModelWriter.Build(Model, folder, MaterialLibrary.InstrumentLibraryFolders);
        if (Attribution.FileStamp is { Length: > 0 } stamp)
            export.Text += (export.Text.EndsWith('\n') ? "" : "\r\n") + stamp + "\r\n";
        FsModelWriter.Save(export, path);
        return export.Notes.ToList();
    }

    /// <summary>The model as JSON, in the model-file format, stamped "Powered by Film Sense" (FS Studio ignores the
    /// stamp field).</summary>
    public string ToJson()
    {
        var jo = JObject.FromObject(Model, JsonSerializer.Create(ModelJson));
        if (Attribution.FileStamp is { Length: > 0 } stamp) jo["PoweredBy"] = stamp;
        return jo.ToString(Formatting.Indented);
    }

    // ---------------------------------------------------------------------------------------------------------------

    internal static readonly JsonSerializerSettings ModelJson = new()
    {
        TypeNameHandling = TypeNameHandling.Auto,
        SerializationBinder = new LegacyTypeBinder(),
    };

    private static bool IsRoughnessLayer(LayerModel l) => l.Material is EMAModel { IsRoughness: true };

    private ModelLayer InsertAt(int listIndex, Material material, double thicknessNm, bool fitThickness)
    {
        if (!(thicknessNm >= 0)) throw new ArgumentOutOfRangeException(nameof(thicknessNm), "The thickness is in nm, 0 or more.");
        int films = Model.Layers.Count(l => !l.IsSubstrate && !IsRoughnessLayer(l));
        var layer = LayerFactory.CreateFilm(material.Copy(), films, material.Name, thicknessNm);
        layer.Thickness.Fit = fitThickness;
        Model.Layers.Insert(listIndex, layer);
        LayerFactory.RecalculateLayerIndices(Model);
        NotifyChanged();
        return new ModelLayer(this, layer);
    }

    private FitParameter Find(string key)
    {
        var all = Optimize.CollectAllParamsForModel(Model);
        if (all.TryGetValue(key, out var p)) return p;
        var ci = all.Values.FirstOrDefault(v => string.Equals(v.Name, key, StringComparison.OrdinalIgnoreCase));
        return ci ?? throw new KeyNotFoundException($"The model has no parameter \"{key}\". See FilmModel.Parameters for the keys.");
    }

    internal static ModelParameter ToRecord(ModelObject m, FitParameter p)
    {
        int? layer = null;
        if (p.LayerIndex >= 0)
            layer = p.LayerIndex < m.Layers.Count
                ? p.LayerIndex - Math.Max(0, m.Layers.FindIndex(l => l.IsSubstrate))
                : -(p.LayerIndex - m.Layers.Count + 1);
        return new ModelParameter(p.Name, p.Ref.Name, p.Ref.Value, p.Ref.Fit, p.Ref.Min, p.Ref.Max, p.Ref.Unit ?? "", layer);
    }
}

/// <summary>
/// Model-wide options, as on FS Studio's model screen. Each option's parameter (a model-wide key for
/// <see cref="FilmModel.SetParameter"/>) exists while the option is on.
/// </summary>
public sealed class ModelOptions
{
    private readonly FilmModel _owner;
    internal ModelOptions(FilmModel owner) => _owner = owner;
    private ModelObject _m => _owner.Model;
    private void Set(Action change) { change(); _owner.NotifyChanged(); }

    /// <summary>Thickness non-uniformity across the measurement spot (all film thicknesses vary together; Gaussian,
    /// FWHM in % of the thickness). Parameter <c>NonUniformityPct</c>.</summary>
    public bool ThicknessNonUniformity { get => _m.ThicknessNonUniformityEnabled; set => Set(() => _m.ThicknessNonUniformityEnabled = value); }

    /// <summary>Spread of the angle of incidence (Gaussian, FWHM in degrees). Parameter <c>AngleSpread</c>.</summary>
    public bool AngleSpread { get => _m.AngleSpreadEnabled; set => Set(() => _m.AngleSpreadEnabled = value); }

    /// <summary>Light reflected from the back of a transparent substrate. Parameter <c>BacksidePct</c> (% of it that
    /// reaches the detector). Needed for backside films.</summary>
    public bool BacksideReflection { get => _m.IncludeBacksideReflection; set => Set(() => _m.IncludeBacksideReflection = value); }

    /// <summary>The data is transmission ellipsometry (with <see cref="BacksideReflection"/> on).</summary>
    public bool TransmissionEllipsometry { get => _m.TransmissionEllipsometry; set => Set(() => _m.TransmissionEllipsometry = value); }

    /// <summary>A wavelength-dependent Delta offset (window birefringence). Parameters <c>DeltaOffset1</c>, <c>DeltaOffset2</c>.</summary>
    public bool DeltaOffset { get => _m.DeltaOffsetEnabled; set => Set(() => _m.DeltaOffsetEnabled = value); }

    /// <summary>
    /// The data wavelengths (nm) that get the wavelength shift, the model-wide parameter <c>WavelengthShift</c> (nm;
    /// the model is computed at wavelength + shift; always present, 0 = no effect). Empty (the default): every
    /// wavelength. A data wavelength within 2 nm of a listed one is that one. For data with more than 12 wavelengths
    /// (a spectrum) the list is not used and the shift is at every wavelength.
    /// </summary>
    public IReadOnlyList<double> WavelengthShiftWavelengths
    {
        get => _m.WavelengthShiftWavelengths.ToArray();
        set => Set(() => _m.WavelengthShiftWavelengths = value?.ToList() ?? new List<double>());
    }

    /// <summary>Fit the measured depolarization along with N, C and S (constrains non-uniformity, angle spread and
    /// backside reflection).</summary>
    public bool FitDepolarization { get => _m.IncludeDepolarization; set => Set(() => _m.IncludeDepolarization = value); }

    /// <summary>Fit reflectance / transmittance data appended to the measurement.</summary>
    public bool FitIntensityData { get => _m.IntensityFitEnabled; set => Set(() => _m.IntensityFitEnabled = value); }

    /// <summary>Correct for the LEDs' bandwidth (on by default, as in FS Studio).</summary>
    public bool LedBandwidthCorrection { get => _m.LedCorrectionEnabled; set => Set(() => _m.LedCorrectionEnabled = value); }

    /// <summary>Roughness thickness convention: true = the film under the roughness gives up half the roughness
    /// thickness (the film thickness includes half of it); false = roughness adds on top; null = FS Studio's setting.</summary>
    public bool? RoughnessStealing { get => _m.RoughnessStealingEnabled; set => Set(() => _m.RoughnessStealingEnabled = value); }
}
