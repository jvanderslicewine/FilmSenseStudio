using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;
using Newtonsoft.Json;

namespace FilmSenseStudio.Analysis;

/// <summary>A sampled range: uniform or log-uniform between Lo and Hi.</summary>
internal sealed class RecipeRange
{
    public double Lo { get; set; }
    public double Hi { get; set; }
    public string Dist { get; set; } = "uniform";

    /// <summary>Probability that the value is exactly 0 (nuisances).</summary>
    public double ZeroFrac { get; set; }

    /// <summary>Substrates the nuisance applies to (null: all).</summary>
    public List<string> Substrates { get; set; }

    /// <summary>
    /// A FIXED value instead of a range: always applied, never sampled, never a network target (e.g. Si's native
    /// oxide at 2 nm -- with no independent sensitivity for most samples, defining it beats asking for it).
    /// </summary>
    public double? Value { get; set; }

    public bool IsFixed => Value.HasValue;

    /// <summary>
    /// A switch threshold (nuisances): a value below it means OFF. Non-zero draws come from [OffBelow, Hi] (the data
    /// holds no undetectable sliver between 0 and it), and the model builder switches the effect off below it. Lo
    /// stays the network's range (Lo = 0 = off). Backside: 5 % (≈ RMSE 3-4 on dielectrics, measured).
    /// </summary>
    public double? OffBelow { get; set; }

    public bool IsOff(double v) => OffBelow is { } t ? v < t : v <= 0;

    /// <summary>Maps a unit-cube coordinate u ∈ [0,1) onto the range (a fixed value: that value).</summary>
    public double Map(double u)
    {
        if (Value is { } v) return v;
        double lo = OffBelow is { } t ? Math.Max(Lo, t) : Lo;
        return Dist == "log" && lo > 0 && Hi > 0
            ? Math.Exp(Math.Log(lo) + u * (Math.Log(Hi) - Math.Log(lo)))
            : lo + u * (Hi - lo);
    }
}

/// <summary>Thickness: a mixture of log-uniform (thin, densified) and uniform (thick, fringe coverage).</summary>
internal sealed class RecipeThickness
{
    public double LogFrac { get; set; } = 0.35;
    public double LogLo { get; set; } = 1;
    public double LogHi { get; set; } = 60;
    public double UniLo { get; set; } = 20;
    public double UniHi { get; set; } = 2000;

    public double Map(double uChoice, double u) => uChoice < LogFrac
        ? Math.Exp(Math.Log(LogLo) + u * (Math.Log(LogHi) - Math.Log(LogLo)))
        : UniLo + u * (UniHi - UniLo);
}

internal sealed class RecipeFilter
{
    public double? NMin { get; set; }
    public double? NMax { get; set; }
    public double? KMax { get; set; }
}

internal sealed class RecipeClass
{
    public string Description { get; set; }
    public RecipeThickness Thickness { get; set; }
    public Dictionary<string, RecipeRange> Params { get; set; } = new();
    public Dictionary<string, double> Constraints { get; set; } = new();
    public RecipeFilter Filter { get; set; }

    /// <summary>Substrates this class is generated/trained on (null = all).</summary>
    public List<string> Substrates { get; set; }

    /// <summary>The film model this class builds, as one of the built-in classes ("taucLorentz", ...): a class with its own
    /// ranges and structure on the same dispersion model (siGe: a Tauc-Lorentz film). Null = the class's own name.</summary>
    public string Model { get; set; }

    /// <summary>False: the film sits directly on the substrate, with no native oxide under it (an epitaxial film: SiGe on
    /// Si), whatever the recipe's native-oxide nuisance says.</summary>
    public bool NativeOxide { get; set; } = true;

    public bool OnSubstrate(string sub) => Substrates == null || Substrates.Count == 0 || Substrates.Contains(sub);

    public double C(string key, double fallback) => Constraints != null && Constraints.TryGetValue(key, out var v) ? v : fallback;
}

/// <summary>One layer of a two-layer stack: a recipe class (sampled like that class, labels prefixed) or a fixed
/// library file (thickness only).</summary>
internal sealed class RecipeStackLayer
{
    public string Class { get; set; }
    /// <summary>Library file (relative to the layers folder) with fixed optical constants; used when Class is null.</summary>
    public string File { get; set; }
    public string Label { get; set; }
    /// <summary>This layer's own thickness mixture (stacks without a total).</summary>
    public RecipeThickness Thickness { get; set; }
    /// <summary>With a stack total: this layer's allowed share, nm.</summary>
    public double DMin { get; set; }
    public double DMax { get; set; } = double.MaxValue;
    /// <summary>Bottom only: the layer IS the substrate (semi-infinite; a bulk metal under a film). No thickness:
    /// Thickness_bot is written as 0 with opaque_bot = 1, so the trainer never learns it.</summary>
    public bool AsSubstrate { get; set; }
}

/// <summary>A two-layer stack on the substrate: substrate / [native oxide] / bottom / top (+ complexities).</summary>
internal sealed class RecipeStack
{
    public string Description { get; set; }
    /// <summary>Substrates this stack is generated/trained on (null = Si only, the stacks' original definition).</summary>
    public List<string> Substrates { get; set; }
    public bool OnSubstrate(string sub) => Substrates == null || Substrates.Count == 0 ? sub == "si" : Substrates.Contains(sub);
    public RecipeStackLayer Top { get; set; }
    public RecipeStackLayer Bottom { get; set; }
    /// <summary>A sampled substrate UNDER both layers (two films on a bulk metal: cauchyOnTLOnMetal, tlOnCauchyOnMetal): a
    /// recipe class (or a fixed library file), semi-infinite, replacing the file set's substrate as
    /// <see cref="RecipeStackLayer.AsSubstrate"/> does under one film. Labels sub_*; light reaches it only where
    /// opaque_bot = 0, so the trainer masks them otherwise.</summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public RecipeStackLayer Bulk { get; set; }
    /// <summary>The file set's substrate is replaced (an AsSubstrate bottom or a <see cref="Bulk"/>): no native oxide, no backside.</summary>
    [JsonIgnore]
    public bool ReplacesSubstrate => Bottom?.AsSubstrate == true || Bulk != null;
    /// <summary>When set, the stack thickness is sampled from this and split by a top fraction in <see cref="SplitFrac"/>.</summary>
    public RecipeThickness Total { get; set; }
    public double[] SplitFrac { get; set; } = { 0.05, 0.95 };
    /// <summary>Dielectric/dielectric: |n_top − n_bot| must reach this at one LED or more (else one film optically).</summary>
    public double ContrastMinN { get; set; }
    /// <summary>The bottom layer must differ from the substrate by this (max of |n_bot − n_sub| and k_bot) at one LED or
    /// more, else it is optically part of the substrate (a Cauchy ≈ 1.5 on glass/fused silica). 0 = no check.</summary>
    public double SubstrateContrastMinN { get; set; }
    /// <summary>"top", "bottom" or null: the layer the grading complexity applies to.</summary>
    public string GradeLayer { get; set; }
    public bool NativeOxide { get; set; } = true;
    /// <summary>Overrides of the recipe's complexities for this stack; a null entry drops that one.</summary>
    public Dictionary<string, RecipeRange> Nuisance { get; set; } = new();
}

/// <summary>A named generation run (recipe "batches"): an explicit list of (class or stack, substrate) files and
/// the rows per file, so one pick in the Generate dialog produces exactly that set.</summary>
internal sealed class RecipeBatch
{
    public string Description { get; set; }
    public int Count { get; set; } = 1_000_000;
    public List<RecipeBatchJob> Jobs { get; set; } = new();
}

internal sealed class RecipeBatchJob
{
    /// <summary>A recipe class or stack name.</summary>
    public string Source { get; set; }
    public string Substrate { get; set; }
}

/// <summary>A source of training rows: one recipe class (<see cref="TrainingRecipeSampler"/>) or a two-layer stack
/// (<see cref="TrainingStackSampler"/>). The generator writes LabelNames, FlagNames, nuis_* NuisanceNames, spectra.</summary>
internal interface IRecipeSampler
{
    IReadOnlyList<string> LabelNames { get; }
    IReadOnlyList<string> NuisanceNames { get; }
    IReadOnlyDictionary<string, double> FixedNuisances { get; }
    /// <summary>0/1 columns: "opaque" for a single film; "opaque_top", "opaque_bot" for a stack.</summary>
    IReadOnlyList<string> FlagNames { get; }
    RecipeRow Sample(double[] u);
    /// <summary>Per-label sampling bounds for the file's metadata (the trainer's normalization).</summary>
    IReadOnlyDictionary<string, RecipeRange> LabelBounds { get; }
}

/// <summary>
/// The FS-8 AI training recipes (Assets\ML\fs8_training_recipes.json): per-class physical ranges, the thickness
/// mixture, the opacity rule, the physicality filter and the nuisances (native oxide, backside, roughness, grading,
/// non-uniformity). The PyTorch trainer reads the same file, so the ranges are defined once.
/// </summary>
internal sealed class TrainingRecipe
{
    /// <summary>Bump on every range change: each export records the version it was trained on (recipe_version), and the
    /// app logs an export whose version or film ranges differ from the recipe's.</summary>
    public int Version { get; set; }
    public RecipeThickness Thickness { get; set; } = new();
    public Dictionary<string, double> Opacity { get; set; } = new();
    public RecipeFilter Filter { get; set; } = new();
    public Dictionary<string, RecipeRange> Nuisance { get; set; } = new();
    public Dictionary<string, RecipeClass> Classes { get; set; } = new();
    public Dictionary<string, RecipeStack> Stacks { get; set; } = new();
    public Dictionary<string, RecipeBatch> Batches { get; set; } = new();

    public static string DefaultPath => Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, "Assets", "ML", "fs8_training_recipes.json");

    public static TrainingRecipe Load(string path = null)
        => JsonConvert.DeserializeObject<TrainingRecipe>(FilmSenseStudio.Services.AssetFiles.ReadAllText(path ?? DefaultPath))
           ?? throw new InvalidDataException("The training recipe file is empty.");

    private static volatile Dictionary<string, string> _kinds;

    /// <summary>The built-in film model of recipe class <paramref name="className"/> (<see cref="RecipeClass.Model"/>; siGe
    /// is "taucLorentz"); the name itself for a built-in class, a stack or anything the recipe doesn't know. The bundled
    /// recipe's classes are read once (a failed read is not remembered: the AI files open only under a license).</summary>
    public static string KindOf(string className)
    {
        if (className == null) return null;
        var kinds = _kinds;
        if (kinds == null)
        {
            try { _kinds = kinds = Load().Classes.ToDictionary(kv => kv.Key, kv => kv.Value.Model ?? kv.Key); }
            catch { return className; }
        }
        return kinds.TryGetValue(className, out var k) ? k : className;
    }

    /// <summary>A layers-library file (written with '\' in the recipe and the code) on any OS. The loader turns a missing
    /// file into a default Cauchy silently -- on Linux (FsPhysics) "Dielectrics\SiO2 ..." was one file name, and the training
    /// physics used that Cauchy instead of the thermal SiO2 the data was generated with; a wrong layers folder made every
    /// substrate and oxide that Cauchy -- so a missing file throws.</summary>
    public static (IMaterialModel Material, string Label) LoadLibraryFile(string layersDir, string file)
    {
        string path = Path.Combine(layersDir, file.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) throw new FileNotFoundException($"Layer library file not found: {path}", path);
        return MaterialFileLoader.Load(path);
    }
}

/// <summary>One accepted training row: the network labels, the nuisances, the opacity flag and the built model.</summary>
internal sealed class RecipeRow
{
    public Dictionary<string, double> Labels { get; } = new();
    public Dictionary<string, double> Nuisance { get; } = new();
    public bool Opaque { get; set; }
    /// <summary>The sampler's 0/1 flag columns (<see cref="IRecipeSampler.FlagNames"/>).</summary>
    public Dictionary<string, double> Flags { get; } = new();
    public ModelObject Model { get; set; }
}

/// <summary>
/// Samples one physically valid row of a recipe class from a unit-cube vector (Latin-hypercube coordinates):
/// reparameterizations keep constraints by construction (En = Eg + dEn, Cauchy B under its A-dependent ceiling,
/// Gaussians ordered), the rest are rejected (returns null). Then builds the full structure: substrate (+ native
/// oxide on Si), the film (graded when the grading nuisance is non-zero), roughness, non-uniformity, backside.
/// </summary>
internal sealed class TrainingRecipeSampler : IRecipeSampler
{
    /// <summary>Unit-cube dimensions a row may use (LHS width).</summary>
    public const int Dims = 32;

    /// <summary>The FS-8 LED window, nm (filters and the opacity rule use these).</summary>
    private readonly double[] _wls;
    private readonly TrainingRecipe _recipe;
    private readonly RecipeClass _cls;
    private readonly string _className;
    /// <summary>The built-in film model the class builds (<see cref="RecipeClass.Model"/>, else its name).</summary>
    private readonly string _kind;
    private readonly string _substrate;
    private readonly LayerModel _substrateLayer;
    private readonly IMaterialModel _oxide;

    /// <param name="nativeOxide">The native oxide's material on Si; null builds every model without it (the AI's
    /// no-native-oxide check). A class with <see cref="RecipeClass.NativeOxide"/> false never has one.</param>
    public TrainingRecipeSampler(TrainingRecipe recipe, string className, string substrate, double[] wavelengths,
        LayerModel substrateLayer, IMaterialModel nativeOxide)
    {
        _recipe = recipe;
        _className = className;
        _cls = recipe.Classes.TryGetValue(className, out var c) ? c : throw new ArgumentException($"No recipe class '{className}'.");
        _kind = _cls.Model ?? className;
        _substrate = substrate;
        _wls = wavelengths;
        _substrateLayer = substrateLayer;
        _oxide = _cls.NativeOxide ? nativeOxide : null;
    }

    /// <summary>The label columns this class writes, in order.</summary>
    public IReadOnlyList<string> LabelNames => new[] { "Thickness" }
        .Concat(OnFlag(_className, _cls) is { } f ? new[] { f } : Array.Empty<string>())
        .Concat(_cls.Params.Keys).ToList();

    /// <summary>The class's 0/1 switch label, if it has one: multiOsc TL_on (Tauc-Lorentz edge), metal L2_on (second
    /// Lorentz, when the recipe defines L2_*). Off = that term's labels have no effect (the trainer masks them).</summary>
    public static string OnFlag(string className, RecipeClass cls)
    {
        string kind = cls?.Model ?? className;
        return kind.StartsWith("multiOsc", StringComparison.Ordinal) ? "TL_on"
            : kind == "metal" && cls.Params.ContainsKey("L2_En") ? "L2_on" : null;
    }

    private bool Applies(RecipeRange r) => r.Substrates == null || r.Substrates.Contains(_substrate);

    /// <summary>The SAMPLED nuisances on this substrate, in order (the nuis_* columns, the physics engine's nuisance
    /// inputs and the experts' nuisance targets).</summary>
    public IReadOnlyList<string> NuisanceNames => _recipe.Nuisance
        .Where(kv => Applies(kv.Value) && !kv.Value.IsFixed).Select(kv => kv.Key).ToList();

    public IReadOnlyList<string> FlagNames { get; } = new[] { "opaque" };

    public IReadOnlyDictionary<string, RecipeRange> LabelBounds => _cls.Params;

    /// <summary>The FIXED nuisances on this substrate (always applied at their value); no native oxide for a class without
    /// one (<see cref="RecipeClass.NativeOxide"/>).</summary>
    public IReadOnlyDictionary<string, double> FixedNuisances => _recipe.Nuisance
        .Where(kv => Applies(kv.Value) && kv.Value.IsFixed && (kv.Key != "nativeOxideNm" || _cls.NativeOxide))
        .ToDictionary(kv => kv.Key, kv => kv.Value.Value!.Value);

    private sealed class Cursor
    {
        private readonly double[] _u;
        private int _i;
        public Cursor(double[] u) => _u = u;
        public double Next() => _i < _u.Length ? _u[_i++] : throw new InvalidOperationException("Recipe row needs more unit-cube dimensions.");
    }

    /// <summary>One row from unit-cube vector <paramref name="u"/> (length ≥ <see cref="Dims"/>), or null if rejected.</summary>
    public RecipeRow Sample(double[] u)
    {
        var cur = new Cursor(u);
        var row = new RecipeRow();
        var th = _cls.Thickness ?? _recipe.Thickness;
        double d = th.Map(cur.Next(), cur.Next());
        row.Labels["Thickness"] = d;

        var p = new Dictionary<string, double>();
        var film = SampleFilm(cur.Next, p);
        if (film == null) return null;
        foreach (var (k, v) in p) row.Labels[k] = v;

        // Physicality on the LED grid, and whether light reaches the substrate at any LED.
        if (!Physical(film, out _, out var kk)) return null;
        double floor = _recipe.Opacity.TryGetValue("transmissionFloor", out var tf) ? tf : 1e-3;
        double bestT = 0;
        for (int w = 0; w < _wls.Length; w++) bestT = Math.Max(bestT, Math.Exp(-4 * Math.PI * kk[w] * d / _wls[w]));
        row.Opaque = bestT < floor;
        row.Flags["opaque"] = row.Opaque ? 1 : 0;

        // Nuisances: sampled ones each take their own dimensions (zeroFrac of them exactly 0); fixed ones are
        // applied at their value (not in the row's columns).
        foreach (var (name, range) in _recipe.Nuisance)
        {
            if (!Applies(range) || range.IsFixed) continue;
            double uz = cur.Next(), uv = cur.Next();
            row.Nuisance[name] = uz < range.ZeroFrac ? 0.0 : range.Map(uv);
        }

        row.Model = Build(film, d, WithFixed(row.Nuisance));
        return row;
    }

    /// <summary>
    /// This class's film from unit-cube coordinates drawn through <paramref name="next"/>: every class parameter first
    /// (recipe order), then the class's own extra draw (multiOsc TL_on); the values land in <paramref name="p"/>.
    /// Null when a constraint rejects it. The stack sampler draws each layer through here.
    /// </summary>
    internal IMaterialModel SampleFilm(Func<double> next, Dictionary<string, double> p)
    {
        foreach (var (name, range) in _cls.Params) p[name] = range.Map(next());
        return _kind switch
        {
            "cauchy" => Cauchy(p),
            "taucLorentz" => TaucLorentz(p),
            "metal" => Metal(p, _cls.Params.ContainsKey("L2_En") ? next() : 1),
            "tco" => Tco(p),
            "multiOsc1" or "multiOsc2" => MultiOsc(p, next(), null),
            _ => throw new ArgumentException($"No sampler for class '{_className}'."),
        };
    }

    /// <summary>The class's physicality filter on the LED grid (n, k finite and inside the class/recipe limits).</summary>
    internal bool Physical(IMaterialModel film, out double[] n, out double[] k)
    {
        (n, k, _) = film.CalculateOpticalConstants(_wls);
        var f = _cls.Filter;
        double nMin = f?.NMin ?? _recipe.Filter.NMin ?? 0, nMax = f?.NMax ?? _recipe.Filter.NMax ?? 99, kMax = f?.KMax ?? _recipe.Filter.KMax ?? 99;
        for (int w = 0; w < _wls.Length; w++)
            if (!double.IsFinite(n[w]) || !double.IsFinite(k[w]) || n[w] < nMin || n[w] > nMax || k[w] < 0 || k[w] > kMax) return false;
        return true;
    }

    // ---- classes: reparameterize where a constraint allows it, reject otherwise (then FilmFromLabels builds it) ----

    private IMaterialModel Cauchy(Dictionary<string, double> p)
    {
        // B under its A-dependent ceiling (dispersion grows with index): B = u·Bmax(A), u from the sampled B's position.
        var rB = _cls.Params["B"];
        double frac = rB.Hi > rB.Lo ? (p["B"] - rB.Lo) / (rB.Hi - rB.Lo) : 0;
        p["B"] = Math.Max(0, frac * CauchyBMax(p["A"]));
        double lamUm = _wls.Min() / 1000.0;
        if (p["A"] + p["B"] / (lamUm * lamUm) > _cls.C("n369Max", 2.8)) return null;
        return FilmFromLabels(p);
    }

    /// <summary>The Cauchy B ceiling at index A (dispersion grows with index).</summary>
    public double CauchyBMax(double a)
        => Math.Min(_cls.Params["B"].Hi, _cls.C("bIntercept", 0.004) + _cls.C("bSlope", 0.03) * (a - 1.2));

    private IMaterialModel TaucLorentz(Dictionary<string, double> p)
    {
        double en = p["Eg"] + p["dEn"];
        if (en > _cls.C("enMax", 10) || p["Br"] >= _cls.C("brMaxOverEn", 1.9) * en) return null;
        var film = FilmFromLabels(p);
        if (Eps2Peak(((OscillatorModel)film).Params.Oscillators[0]) > _cls.C("eps2PeakMax", 35)) return null;
        return film;
    }

    private IMaterialModel Metal(Dictionary<string, double> p, double uL2On)
    {
        if (p.ContainsKey("L2_En"))
        {
            bool on = uL2On < _cls.C("l2OnFrac", 0.5);
            p["L2_on"] = on ? 1 : 0;
            if (on)
            {
                // two interband terms at least the minimum apart, ordered by energy (L below L2) so the labels are unique
                if (Math.Abs(p["L2_En"] - p["L_En"]) < _cls.C("lorentzMinSepEv", 0.3)) return null;
                if (p["L2_En"] < p["L_En"])
                    foreach (var s in new[] { "En", "Br", "Amp" })
                        (p[$"L_{s}"], p[$"L2_{s}"]) = (p[$"L2_{s}"], p[$"L_{s}"]);
            }
        }
        return FilmFromLabels(p);
    }

    private IMaterialModel Tco(Dictionary<string, double> p)
    {
        if (p["Ep"] / Math.Sqrt(p["Einf"]) > _cls.C("screenedPlasmaMaxEv", 1.3)) return null;
        if (p["TL_Br"] >= _cls.C("brMaxOverEn", 1.9) * (p["TL_Eg"] + p["TL_dEn"])) return null;
        return FilmFromLabels(p);
    }

    private IMaterialModel MultiOsc(Dictionary<string, double> p, double uTlOn, RecipeRow row)
    {
        bool tlOn = uTlOn < _cls.C("tlOnFrac", 0.5);
        p["TL_on"] = tlOn ? 1 : 0;
        if (tlOn && p["TL_Br"] >= _cls.C("brMaxOverEn", 1.9) * (p["TL_Eg"] + p["TL_dEn"])) return null;
        if (p.ContainsKey("G2_En"))
        {
            // Two bands at least the minimum apart, ordered by energy (G1 below G2) so the labels are unique.
            if (Math.Abs(p["G2_En"] - p["G1_En"]) < _cls.C("gaussianMinSepEv", 0.3)) return null;
            if (p["G2_En"] < p["G1_En"])
                foreach (var s in new[] { "En", "Br", "Amp" })
                    (p[$"G1_{s}"], p[$"G2_{s}"]) = (p[$"G2_{s}"], p[$"G1_{s}"]);
        }
        return FilmFromLabels(p);
    }

    /// <summary>
    /// The film of this class from its label values (the recipe's names; TL: En = Eg + dEn; multiOsc: TL_on ≥ 0.5 adds
    /// the Tauc-Lorentz edge). No checks: the sampler checks before, and the physics engine (FsPhysics) builds the
    /// network's predictions through here after <see cref="Sanitize"/>.
    /// </summary>
    public IMaterialModel FilmFromLabels(IReadOnlyDictionary<string, double> p)
    {
        switch (_kind)
        {
            case "cauchy":
            {
                var cp = new CauchyParameters();
                cp.A.Value = p["A"];
                cp.B.Value = p["B"];
                cp.C.Value = 0; cp.kAmp.Value = 0;
                return new CauchyModel(cp);
            }
            case "taucLorentz":
            {
                var tl = new TaucLorentzOscillator(p["Amp"], p["Br"], p["Eg"] + p["dEn"], p["Eg"], enabled: true);
                // a class trained past the oscillator's amplitude limit (siGe, to 2500): the fit may go as far
                if (_cls.Params.TryGetValue("Amp", out var ar) && Math.Max(ar.Lo, ar.Hi) > tl.Amp.Max) tl.Amp.Max = 1.5 * Math.Max(ar.Lo, ar.Hi);
                return OscillatorFilm(p["Einf"], 0, 11, tl);
            }
            case "metal":
            {
                var oscs = new List<OscillatorBase>
                {
                    new DrudeOscillator(p["Ep"], p["Drude_Br"], enabled: true),
                    new LorentzOscillator(p["L_Amp"], p["L_Br"], p["L_En"], enabled: true),
                };
                if (p.TryGetValue("L2_on", out var l2) && l2 >= 0.5)
                    oscs.Add(new LorentzOscillator(p["L2_Amp"], p["L2_Br"], p["L2_En"], enabled: true));
                return OscillatorFilm(p["Einf"], 0, 11, oscs.ToArray());
            }
            case "tco":
                return OscillatorFilm(p["Einf"], 0, 11,
                    new DrudeOscillator(p["Ep"], p["Drude_Br"], enabled: true),
                    new TaucLorentzOscillator(p["TL_Amp"], p["TL_Br"], p["TL_Eg"] + p["TL_dEn"], p["TL_Eg"], enabled: true));
            case "multiOsc1":
            case "multiOsc2":
            {
                var oscs = new List<OscillatorBase>();
                if (p.TryGetValue("TL_on", out var on) && on >= 0.5)
                    oscs.Add(new TaucLorentzOscillator(p["TL_Amp"], p["TL_Br"], p["TL_Eg"] + p["TL_dEn"], p["TL_Eg"], enabled: true));
                for (int g = 1; p.ContainsKey($"G{g}_En"); g++)
                    oscs.Add(new GaussianOscillator(p[$"G{g}_Amp"], p[$"G{g}_Br"], p[$"G{g}_En"], enabled: true));
                return OscillatorFilm(p["Einf"], p["UVAmp"], p["UVEn"], oscs.ToArray());
            }
            default:
                throw new ArgumentException($"No film for class '{_className}' (model '{_kind}').");
        }
    }

    /// <summary>
    /// Makes arbitrary (predicted) label values safe to evaluate: every value inside its recipe range, and the
    /// dispersion constraints that keep the formulas finite (TL: dEn &gt; 0 and Br &lt; 1.95·En). Returns a copy.
    /// </summary>
    public Dictionary<string, double> Sanitize(IReadOnlyDictionary<string, double> labels)
    {
        var p = new Dictionary<string, double>(labels);
        foreach (var (name, r) in _cls.Params)
            if (p.TryGetValue(name, out var v))
                p[name] = double.IsFinite(v) ? Math.Clamp(v, Math.Min(r.Lo, r.Hi), Math.Max(r.Lo, r.Hi)) : r.Lo;
        void BrUnder(string br, string eg, string den)
        {
            if (p.ContainsKey(br) && p.ContainsKey(eg) && p.ContainsKey(den))
                p[br] = Math.Min(p[br], 1.95 * (p[eg] + Math.Max(1e-3, p[den])));
        }
        BrUnder("Br", "Eg", "dEn");
        BrUnder("TL_Br", "TL_Eg", "TL_dEn");
        return p;
    }

    /// <summary>The whole structure for given labels, thickness and nuisances (what the physics engine evaluates).</summary>
    public ModelObject BuildModel(IReadOnlyDictionary<string, double> labels, double thickness, IReadOnlyDictionary<string, double> nuisance)
        => Build(FilmFromLabels(Sanitize(labels)), Math.Max(0, thickness), WithFixed(nuisance));

    /// <summary>The sampled nuisances plus the fixed ones (a fixed value always wins).</summary>
    private Dictionary<string, double> WithFixed(IReadOnlyDictionary<string, double> sampled)
    {
        var all = new Dictionary<string, double>(sampled);
        foreach (var (k, v) in FixedNuisances) all[k] = v;
        return all;
    }

    /// <summary>The TL ε2 peak over 0.5–12 eV (a coarse grid is plenty for the cap).</summary>
    private static double Eps2Peak(OscillatorBase o)
    {
        double peak = 0;
        for (double e = 0.5; e <= 12; e += 0.05) peak = Math.Max(peak, o.EvaluateEpsilon(e).de2);
        return peak;
    }

    private static OscillatorModel OscillatorFilm(double einf, double uvAmp, double uvEn, params OscillatorBase[] oscs)
    {
        var pars = new OscillatorParameters();
        pars.Background.Einf.Value = einf;
        pars.Background.UVAmp.Value = uvAmp;
        pars.Background.UVEn.Value = uvEn;
        pars.Background.IRAmp.Value = 0;
        foreach (var o in oscs) { o.Enabled = true; pars.Oscillators.Add(o); }
        return new OscillatorModel(pars);
    }

    /// <summary>Substrate (+ native oxide) + film (graded if needed) + roughness, with non-uniformity and backside.</summary>
    private ModelObject Build(IMaterialModel film, double d, Dictionary<string, double> nuis)
    {
        var m = new ModelObject
        {
            IncludeDepolarization = true,
            RoughnessStealingEnabled = false,   // roughness adds on top (the film thickness is the film's own)
        };
        m.Layers.Add(_substrateLayer.DeepClone<LayerModel>());

        if (nuis.TryGetValue("nativeOxideNm", out var ox) && ox > 0 && _oxide != null)
        {
            // the native oxide is DEFINED (fixed 2 nm on Si), never fitted: it trades with the film and roughness
            var oxLayer = LayerFactory.CreateFilm(_oxide.DeepClone<IMaterialModel>(), 1, "Native oxide", ox);
            oxLayer.Thickness.Fit = false;
            m.Layers.Add(oxLayer);
        }

        IMaterialModel filmMat = film;
        if (nuis.TryGetValue("gradingPct", out var g) && g != 0)
        {
            var graded = new GradedModel(film);
            graded.Inhomogeneity.Value = g;
            filmMat = graded;
        }
        m.Layers.Add(LayerFactory.CreateFilm(filmMat, 0, "Film", d));
        LayerFactory.RecalculateLayerIndices(m);

        if (nuis.TryGetValue("roughnessNm", out var r) && r > 0)
            LayerFactory.AddRoughness(m, r);

        if (nuis.TryGetValue("nonUniformityPct", out var nu) && nu > 0)
        {
            m.ThicknessNonUniformityEnabled = true;
            m.NonUniformityPercent.Value = nu;
        }

        // below the recipe's offBelow (or 0) = no backside (suppressed back surface): switched off, not a sliver
        if (nuis.TryGetValue("backsidePct", out var b)
            && !(_recipe.Nuisance.TryGetValue("backsidePct", out var br) ? br.IsOff(b) : b <= 0))
        {
            m.IncludeBacksideReflection = true;
            m.BacksidePercent.Value = b;
        }
        return m;
    }
}

/// <summary>
/// Samples one two-layer stack row (recipe "stacks"): substrate / [fixed native oxide] / bottom / top, each layer a recipe
/// class sampled exactly like that class (its params, constraints and physicality filter, through the class's own
/// <see cref="TrainingRecipeSampler"/>) or a fixed library file (thickness only). Thickness: a stack total split by a
/// top fraction (each layer within its dMin..dMax), or each layer's own mixture. Dielectric/dielectric rows need index
/// contrast. Complexities: roughness on the top surface, grading on the stack's grade layer, non-uniformity on the
/// whole stack. Labels: Thickness_top, Thickness_bot, top_*, bot_* (and sub_* for a sampled bulk substrate under both
/// layers, <see cref="RecipeStack.Bulk"/>); flags opaque_top, opaque_bot.
/// </summary>
internal sealed class TrainingStackSampler : IRecipeSampler
{
    private readonly TrainingRecipe _recipe;
    private readonly RecipeStack _st;
    private readonly double[] _wls;
    private readonly LayerModel _substrateLayer;
    private readonly IMaterialModel _oxide;
    private readonly TrainingRecipeSampler _top, _bot, _sub;      // null for a fixed-file layer (_sub: also with no bulk)
    private readonly IMaterialModel _topFixed, _botFixed, _subFixed;
    private readonly List<(string Name, RecipeRange Range)> _nuis;
    private readonly Dictionary<string, double> _fixedNuis;
    private readonly RecipeRange? _backside;                 // this stack's backside range (its override, else the recipe's)
    private readonly double[] _nSub;                         // substrate n at the LEDs (substrate-contrast filter)

    public TrainingStackSampler(TrainingRecipe recipe, string stackName, string substrate, double[] wavelengths,
        LayerModel substrateLayer, IMaterialModel nativeOxide, string layersDir)
    {
        _recipe = recipe;
        _st = recipe.Stacks.TryGetValue(stackName, out var s) ? s : throw new ArgumentException($"No recipe stack '{stackName}'.");
        if (!_st.OnSubstrate(substrate)) throw new ArgumentException($"Recipe stack '{stackName}' is not defined on '{substrate}'.");
        _wls = wavelengths;
        _substrateLayer = substrateLayer;
        _oxide = nativeOxide;
        (_top, _topFixed) = Layer(_st.Top);
        // (a bulk substrate's optics vary per row: Sample checks the contrast against each row's own)
        _nSub = _st.SubstrateContrastMinN > 0 && _st.Bulk == null ? substrateLayer.Material.CalculateOpticalConstants(wavelengths).n : null;
        (_bot, _botFixed) = Layer(_st.Bottom);
        if (_st.Bulk != null) (_sub, _subFixed) = Layer(_st.Bulk);

        (TrainingRecipeSampler, IMaterialModel) Layer(RecipeStackLayer l) => l.Class != null
            ? (new TrainingRecipeSampler(recipe, l.Class, substrate, wavelengths, substrateLayer, nativeOxide), null)
            : (null, TrainingRecipe.LoadLibraryFile(layersDir, l.File).Material);

        // complexities: the recipe's (this substrate's) with the stack's overrides; grading only with a grade layer;
        // the native oxide only when the stack has one
        _nuis = new();
        _fixedNuis = new();
        foreach (var (name, r0) in recipe.Nuisance)
        {
            var r = _st.Nuisance != null && _st.Nuisance.TryGetValue(name, out var o) ? o : r0;
            if (r == null || (r.Substrates != null && !r.Substrates.Contains(substrate))) continue;
            if (name == "gradingPct" && _st.GradeLayer == null) continue;
            if (name == "nativeOxideNm" && (!_st.NativeOxide || _st.ReplacesSubstrate)) continue;
            if (name == "backsidePct" && _st.ReplacesSubstrate) continue;   // an opaque bulk substrate has no backside
            if (name == "backsidePct") _backside = r;
            if (r.IsFixed) _fixedNuis[name] = r.Value!.Value;
            else _nuis.Add((name, r));
        }
    }

    public IReadOnlyList<string> LabelNames => new[] { "Thickness_top", "Thickness_bot" }
        .Concat(LayerLabels(_top).Select(n => "top_" + n))
        .Concat(LayerLabels(_bot).Select(n => "bot_" + n))
        .Concat(LayerLabels(_sub).Select(n => "sub_" + n)).ToList();

    private static IEnumerable<string> LayerLabels(TrainingRecipeSampler s) =>
        s == null ? Array.Empty<string>() : s.LabelNames.Where(n => n != "Thickness");

    public IReadOnlyList<string> NuisanceNames => _nuis.Select(x => x.Name).ToList();
    public IReadOnlyDictionary<string, double> FixedNuisances => _fixedNuis;
    public IReadOnlyList<string> FlagNames { get; } = new[] { "opaque_top", "opaque_bot" };

    public IReadOnlyDictionary<string, RecipeRange> LabelBounds
    {
        get
        {
            var b = new Dictionary<string, RecipeRange>();
            if (_top != null) foreach (var (k, v) in _top.LabelBounds) b["top_" + k] = v;
            if (_bot != null) foreach (var (k, v) in _bot.LabelBounds) b["bot_" + k] = v;
            if (_sub != null) foreach (var (k, v) in _sub.LabelBounds) b["sub_" + k] = v;
            return b;
        }
    }

    public RecipeRow Sample(double[] u)
    {
        int i = 0;
        double Next() => i < u.Length ? u[i++] : throw new InvalidOperationException("Recipe row needs more unit-cube dimensions.");
        var row = new RecipeRow();

        // thickness: a stack total split by a top fraction, or each layer's own mixture
        double dTop, dBot;
        if (_st.Total != null)
        {
            double total = _st.Total.Map(Next(), Next());
            double f = _st.SplitFrac[0] + Next() * (_st.SplitFrac[1] - _st.SplitFrac[0]);
            dTop = f * total;
            dBot = total - dTop;
            if (dTop < _st.Top.DMin || dTop > _st.Top.DMax || dBot < _st.Bottom.DMin || dBot > _st.Bottom.DMax) return null;
        }
        else
        {
            dTop = (_st.Top.Thickness ?? _recipe.Thickness).Map(Next(), Next());
            dBot = _st.Bottom.AsSubstrate ? 0 : (_st.Bottom.Thickness ?? _recipe.Thickness).Map(Next(), Next());
        }
        row.Labels["Thickness_top"] = dTop;
        row.Labels["Thickness_bot"] = dBot;

        // each layer exactly as its class samples it (constraints, then the class's physicality filter)
        var pTop = new Dictionary<string, double>();
        var pBot = new Dictionary<string, double>();
        var top = _top != null ? _top.SampleFilm(Next, pTop) : _topFixed.DeepClone<IMaterialModel>();
        if (top == null) return null;
        var bot = _bot != null ? _bot.SampleFilm(Next, pBot) : _botFixed.DeepClone<IMaterialModel>();
        if (bot == null) return null;
        // a bulk substrate under both layers: sampled like its class too, after the two layers
        var pSub = new Dictionary<string, double>();
        IMaterialModel sub = null;
        if (_st.Bulk != null)
        {
            sub = _sub != null ? _sub.SampleFilm(Next, pSub) : _subFixed.DeepClone<IMaterialModel>();
            if (sub == null) return null;
        }
        if (!Optics(_top, top, out var nT, out var kT) || !Optics(_bot, bot, out var nB, out var kB)) return null;
        double[] nS = null, kS = null;
        if (sub != null && !Optics(_sub, sub, out nS, out kS)) return null;
        foreach (var (k, v) in pTop) row.Labels["top_" + k] = v;
        foreach (var (k, v) in pBot) row.Labels["bot_" + k] = v;
        foreach (var (k, v) in pSub) row.Labels["sub_" + k] = v;

        // two transparent-ish layers with no index contrast are optically one film: the split can't be learned
        if (_st.ContrastMinN > 0 && !Enumerable.Range(0, _wls.Length).Any(w => Math.Abs(nT[w] - nB[w]) >= _st.ContrastMinN))
            return null;
        // a bottom layer matching the substrate (transparent substrates) is optically part of it
        if (_nSub != null && !Enumerable.Range(0, _wls.Length).Any(w =>
                Math.Max(Math.Abs(nB[w] - _nSub[w]), kB[w]) >= _st.SubstrateContrastMinN))
            return null;
        // the same against a bulk substrate, whose n and k are this row's own
        if (nS != null && _st.SubstrateContrastMinN > 0 && !Enumerable.Range(0, _wls.Length).Any(w =>
                Math.Max(Math.Abs(nB[w] - nS[w]), Math.Abs(kB[w] - kS[w])) >= _st.SubstrateContrastMinN))
            return null;

        // opacity, from the top down: through the top layer; through both to the substrate
        double floor = _recipe.Opacity.TryGetValue("transmissionFloor", out var tf) ? tf : 1e-3;
        double tTop = 0, tAll = 0;
        for (int w = 0; w < _wls.Length; w++)
        {
            double aTop = 4 * Math.PI * kT[w] * dTop / _wls[w], aBot = 4 * Math.PI * kB[w] * dBot / _wls[w];
            tTop = Math.Max(tTop, Math.Exp(-aTop));
            tAll = Math.Max(tAll, Math.Exp(-aTop - aBot));
        }
        row.Flags["opaque_top"] = tTop < floor ? 1 : 0;
        row.Flags["opaque_bot"] = tAll < floor || _st.Bottom.AsSubstrate ? 1 : 0;   // a substrate has no thickness to see
        row.Opaque = tTop < floor;

        foreach (var (name, range) in _nuis)
        {
            double uz = Next(), uv = Next();
            row.Nuisance[name] = uz < range.ZeroFrac ? 0.0 : range.Map(uv);
        }

        row.Model = Build(top, dTop, bot, dBot, sub, WithFixed(row.Nuisance));
        return row;
    }

    private bool Optics(TrainingRecipeSampler s, IMaterialModel film, out double[] n, out double[] k)
    {
        if (s != null) return s.Physical(film, out n, out k);
        (n, k, _) = film.CalculateOpticalConstants(_wls);
        return n.Concat(k).All(double.IsFinite);
    }

    /// <summary>The whole stack for given labels (Thickness_top/bot, top_*, bot_*, sub_*) and complexities (the physics engine).</summary>
    public ModelObject BuildModel(IReadOnlyDictionary<string, double> labels, IReadOnlyDictionary<string, double> nuisance)
    {
        IMaterialModel Film(TrainingRecipeSampler s, IMaterialModel fixedMat, string prefix)
        {
            if (s == null) return fixedMat.DeepClone<IMaterialModel>();
            var p = labels.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(kv => kv.Key.Substring(prefix.Length), kv => kv.Value);
            return s.FilmFromLabels(s.Sanitize(p));
        }
        return Build(Film(_top, _topFixed, "top_"), Math.Max(0, labels["Thickness_top"]),
                     Film(_bot, _botFixed, "bot_"), Math.Max(0, labels["Thickness_bot"]),
                     _st.Bulk != null ? Film(_sub, _subFixed, "sub_") : null, WithFixed(nuisance));
    }

    private Dictionary<string, double> WithFixed(IReadOnlyDictionary<string, double> sampled)
    {
        var all = new Dictionary<string, double>(sampled);
        foreach (var (k, v) in _fixedNuis) all[k] = v;
        return all;
    }

    /// <summary>Substrate / [native oxide] / bottom / top (+ grading on the grade layer, roughness on top,
    /// non-uniformity, backside on transparent substrates). An AsSubstrate bottom replaces the substrate: bottom / top;
    /// a bulk replaces it under both layers: bulk / bottom / top.</summary>
    private ModelObject Build(IMaterialModel top, double dTop, IMaterialModel bot, double dBot, IMaterialModel bulk,
        Dictionary<string, double> nuis)
    {
        var m = new ModelObject { IncludeDepolarization = true, RoughnessStealingEnabled = false };
        m.Layers.Add(bulk != null ? LayerFactory.CreateSubstrate(bulk, _st.Bulk.Label ?? "Substrate")
            : _st.Bottom.AsSubstrate ? LayerFactory.CreateSubstrate(bot, _st.Bottom.Label ?? "Substrate")
            : _substrateLayer.DeepClone<LayerModel>());
        if (!_st.ReplacesSubstrate && nuis.TryGetValue("nativeOxideNm", out var ox) && ox > 0 && _oxide != null)
        {
            var oxLayer = LayerFactory.CreateFilm(_oxide.DeepClone<IMaterialModel>(), 1, "Native oxide", ox);
            oxLayer.Thickness.Fit = false;
            m.Layers.Add(oxLayer);
        }
        nuis.TryGetValue("gradingPct", out var g);
        IMaterialModel Graded(IMaterialModel f, string which)
        {
            if (g == 0 || _st.GradeLayer != which) return f;
            var gm = new GradedModel(f);
            gm.Inhomogeneity.Value = g;
            return gm;
        }
        if (!_st.Bottom.AsSubstrate)
            m.Layers.Add(LayerFactory.CreateFilm(Graded(bot, "bottom"), 2, _st.Bottom.Label ?? "Bottom film", dBot));
        m.Layers.Add(LayerFactory.CreateFilm(Graded(top, "top"), 0, _st.Top.Label ?? "Top film", dTop));
        LayerFactory.RecalculateLayerIndices(m);
        if (nuis.TryGetValue("roughnessNm", out var r) && r > 0) LayerFactory.AddRoughness(m, r);
        if (nuis.TryGetValue("nonUniformityPct", out var nu) && nu > 0)
        {
            m.ThicknessNonUniformityEnabled = true;
            m.NonUniformityPercent.Value = nu;
        }
        // on/off by this stack's own range (an override's offBelow), as its labels were drawn
        if (nuis.TryGetValue("backsidePct", out var b) && !(_backside?.IsOff(b) ?? b <= 0))
        {
            m.IncludeBacksideReflection = true;
            m.BacksidePercent.Value = b;
        }
        return m;
    }
}
