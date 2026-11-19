using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSense.Sdk;

/// <summary>A material of the bundled Film Sense library (see <see cref="Material.LibraryList"/>).</summary>
public sealed record LibraryMaterial(string Name, string Category, string FilePath);

/// <summary>How an effective-medium (EMA) layer mixes its two materials.</summary>
public enum EmaMethod
{
    /// <summary>Bruggeman (the usual choice; both materials treated alike).</summary>
    Bruggeman,
    /// <summary>Maxwell Garnett (material 2 as inclusions in material 1).</summary>
    MaxwellGarnett,
    /// <summary>Looyenga.</summary>
    Looyenga,
    /// <summary>Volume average of the permittivities.</summary>
    Linear,
}

/// <summary>
/// The optical constants of a layer: a library material, a material file, or a dispersion model (Cauchy, oscillators,
/// effective medium). A <see cref="Material"/> is a template: each layer made from it gets its own copy, so one
/// material can be used for several layers.
/// <para>Fit flags start the way FS Studio sets them: library and file materials are fixed; a dispersion model's
/// main parameters are fitted (pass <c>fit: false</c> to keep them fixed). Change any of them on the layer afterwards
/// (<see cref="ModelLayer.Fit"/>, <see cref="ModelLayer.Set"/>).</para>
/// </summary>
public sealed class Material
{
    internal IMaterialModel Model { get; }

    /// <summary>The name a layer made from this material gets ("SiO2 (Thermal - Herzinger)", "Cauchy", …).</summary>
    public string Name { get; }

    internal Material(IMaterialModel model, string name)
    {
        Model = model;
        Name = name;
    }

    internal IMaterialModel Copy() => Model.DeepClone();

    public override string ToString() => Name;

    // ---- library and files ----------------------------------------------------------------------------------------

    /// <summary>The bundled material library (Dielectrics, Metals, Semiconductors, and the dispersion templates under
    /// "Functions"), sorted by category and name.</summary>
    public static IReadOnlyList<LibraryMaterial> LibraryList
    {
        get
        {
            Guard.Enter();
            return MaterialLibrary.GetItems().Select(i => new LibraryMaterial(i.Name, i.Category, i.FilePath)).ToList();
        }
    }

    /// <summary>
    /// A material of the bundled library, found the way FS Studio's material search finds it: ignoring case and
    /// punctuation ("sio2 thermal herzinger" finds "SiO2 (Thermal - Herzinger)"). An exact name wins; otherwise the
    /// search must match one material only. "Category/Name" picks within a category ("Semiconductors/Si").
    /// Its parameters are fixed.
    /// </summary>
    public static Material Library(string name)
    {
        Guard.Enter();
        var items = MaterialLibrary.GetItems();
        if (items.Count == 0)
            throw new DirectoryNotFoundException($"The material library is missing (expected in {MaterialLibrary.FolderPath}).");

        string query = name.Trim();
        var pool = items.AsEnumerable();
        int slash = query.LastIndexOfAny(new[] { '/', '\\' });
        if (slash > 0)
        {
            string category = query[..slash];
            pool = pool.Where(i => string.Equals(i.Category, category, StringComparison.OrdinalIgnoreCase));
            query = query[(slash + 1)..];
        }
        var found = MaterialLibrary.Search(query, pool.ToList()).Where(i => i.FilePath != MaterialLibrary.EmaSentinel).ToList();
        if (found.Count == 0)
            throw new KeyNotFoundException($"No library material matches \"{name}\". See Material.LibraryList.");
        var exact = found.Where(i => Key(i.Name) == Key(query)).ToList();
        var pick = exact.Count >= 1 ? exact[0]
            : found.Count == 1 ? found[0]
            : throw new KeyNotFoundException($"\"{name}\" matches several library materials: "
                                             + string.Join(", ", found.Take(8).Select(i => $"{i.Category}/{i.Name}"))
                                             + (found.Count > 8 ? ", …" : "") + ". Use a fuller name.");
        return FromFile(pick.FilePath);
    }

    /// <summary>FS Studio's material search over the bundled library, best matches first ("sio2 thermal" finds
    /// "SiO2 (Thermal - Herzinger)"); for a search box.</summary>
    public static IReadOnlyList<LibraryMaterial> Search(string query, int max = 50)
    {
        Guard.Enter();
        return MaterialLibrary.Search(query, MaterialLibrary.GetItems())
            .Where(i => i.FilePath != MaterialLibrary.EmaSentinel)
            .Take(max)
            .Select(i => new LibraryMaterial(i.Name, i.Category, i.FilePath))
            .ToList();
    }

    /// <summary>Lower-case letters and digits only, subscript digits folded (the library search's matching key).</summary>
    private static string Key(string s) =>
        new(s.Select(ch => ch is >= '₀' and <= '₉' ? (char)('0' + (ch - '₀')) : ch)
             .Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>A material file: FS Studio layer files (.txt, .nk, saved layers), tabulated n,k tables, and the
    /// formats FS Studio opens. Its parameters are fixed.</summary>
    public static Material FromFile(string path)
    {
        Guard.Enter();
        if (!File.Exists(path)) throw new FileNotFoundException("The material file was not found.", path);
        var (material, label) = MaterialFileLoader.Load(path);
        LayerFactory.DisableFits(material);
        return new Material(material, string.IsNullOrWhiteSpace(label) ? Path.GetFileNameWithoutExtension(path) : label);
    }

    // ---- dispersion models ----------------------------------------------------------------------------------------

    /// <summary>
    /// Cauchy: n(λ) = A + B/λ² + C/λ⁴ (λ in µm), with an optional Urbach absorption tail
    /// k(λ) = kAmp·exp(Exp·(1.24/λ − Eg)). With <paramref name="fit"/>, A and B are fitted, and kAmp and Exp too when
    /// kAmp is not 0 (Eg is never fitted: it only moves the tail together with kAmp).
    /// </summary>
    public static Material Cauchy(double a = 1.46, double b = 0.003, double c = 0, double kAmp = 0, double exp = 1.5,
        double eg = 3.5, bool fit = true)
    {
        Guard.Enter();
        var p = new CauchyParameters();
        p.A.Value = a; p.B.Value = b; p.C.Value = c;
        p.kAmp.Value = kAmp; p.Exp.Value = exp; p.Eg.Value = eg;
        if (fit)
        {
            p.A.Fit = p.B.Fit = true;
            if (kAmp != 0) p.kAmp.Fit = p.Exp.Fit = true;
        }
        return new Material(new CauchyModel(p), "Cauchy");
    }

    /// <summary>
    /// Film Sense Cauchy, parameterized at 633 nm: n(λ) = n633 + nSlope·[(1000/λ)² − (1000/633)²], with absorption
    /// k633 and its slope. With <paramref name="fit"/>, n633 and nSlope are fitted, and k633 and kSlope too when k633 is
    /// not 0.
    /// </summary>
    public static Material CauchyFs(double n633 = 1.45, double nSlope = 0.01, double k633 = 0, double kSlope = 2, bool fit = true)
    {
        Guard.Enter();
        var p = new CauchyFsParameters();
        p.N633.Value = n633; p.Nslope.Value = nSlope; p.K633.Value = k633; p.Kslope.Value = kSlope;
        if (fit)
        {
            p.N633.Fit = p.Nslope.Fit = true;
            if (k633 != 0) p.K633.Fit = p.Kslope.Fit = true;
        }
        return new Material(new CauchyFsModel(p), "Cauchy FS");
    }

    /// <summary>
    /// A sum of oscillators on a constant background ε∞ (<paramref name="einf"/>, fixed): Tauc-Lorentz for amorphous
    /// semiconductors and dielectrics with a band gap, Gaussian and Lorentz absorption bands, Drude for free carriers
    /// (metals, transparent conductors). Example: <c>Material.Oscillators(1.0, Oscillator.TaucLorentz(100, 3.5, 1, 1.1))</c>.
    /// </summary>
    public static Material Oscillators(double einf, params Oscillator[] oscillators)
    {
        Guard.Enter();
        var p = new OscillatorParameters();
        p.Background.Einf.Value = einf;
        foreach (var o in oscillators) p.Oscillators.Add(o.Model.Clone());
        string name = oscillators.Length == 1 ? oscillators[0].Kind : "Oscillators";
        return new Material(new OscillatorModel(p), name);
    }

    /// <summary>
    /// An effective-medium mix of two materials: <paramref name="percent2"/> % of <paramref name="material2"/> in
    /// <paramref name="material1"/> (for example porous SiO2 = <c>Ema(sio2, Material.Void, 20)</c>). With
    /// <paramref name="fitPercent"/>, the percentage is fitted. The two materials keep their own fit flags.
    /// </summary>
    public static Material Ema(Material material1, Material material2, double percent2, EmaMethod method = EmaMethod.Bruggeman,
        bool fitPercent = true)
    {
        Guard.Enter();
        if (percent2 is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent2), "The percentage is 0–100.");
        var ema = LayerFactory.CreateEmaFilm();
        ema.Method = (EMAMethod)(int)method;
        var parts = ema.Params.Constituents;
        parts[0].Material = material1.Copy();
        parts[1].Material = material2.Copy();
        parts[0].Fraction.Value = 100 - percent2;
        parts[1].Fraction.Value = percent2;
        parts[1].Fraction.Fit = fitPercent;
        return new Material(ema, $"EMA ({material1.Name} + {material2.Name})");
    }

    /// <summary>Void (n = 1): for an effective-medium mix (porosity) or an air gap.</summary>
    public static Material Void
    {
        get
        {
            Guard.Enter();
            return new(new VoidModel(), "Void");
        }
    }
}

/// <summary>An oscillator of an <see cref="Material.Oscillators"/> material. Energies and broadenings in eV. With
/// <c>fit</c>, the oscillator's amplitude, energy and broadening are fitted (a Tauc-Lorentz band gap Eg stays fixed:
/// free it once the fit has settled).</summary>
public sealed class Oscillator
{
    internal OscillatorBase Model { get; }

    /// <summary>"Tauc-Lorentz", "Gaussian", "Lorentz" or "Drude".</summary>
    public string Kind { get; }

    private Oscillator(OscillatorBase model, string kind)
    {
        Model = model;
        Kind = kind;
    }

    /// <summary>Tauc-Lorentz: amplitude, center energy, broadening and band gap.</summary>
    public static Oscillator TaucLorentz(double amp, double en, double br, double eg, bool fit = true)
    {
        Guard.Enter();
        var o = new TaucLorentzOscillator(amp, br, en, eg, enabled: true);
        o.Amp.Fit = o.En.Fit = o.Br.Fit = fit;
        return new(o, "Tauc-Lorentz");
    }

    /// <summary>Gaussian absorption band: amplitude (peak ε₂), center energy and broadening.</summary>
    public static Oscillator Gaussian(double amp, double en, double br, bool fit = true)
    {
        Guard.Enter();
        var o = new GaussianOscillator(amp, br, en, enabled: true);
        o.Amp.Fit = o.En.Fit = o.Br.Fit = fit;
        return new(o, "Gaussian");
    }

    /// <summary>Lorentz oscillator: amplitude, center energy and broadening.</summary>
    public static Oscillator Lorentz(double amp, double en, double br, bool fit = true)
    {
        Guard.Enter();
        var o = new LorentzOscillator(amp, br, en, enabled: true);
        o.Amp.Fit = o.En.Fit = o.Br.Fit = fit;
        return new(o, "Lorentz");
    }

    /// <summary>Drude (free carriers): plasma energy and broadening.</summary>
    public static Oscillator Drude(double ep, double br, bool fit = true)
    {
        Guard.Enter();
        var o = new DrudeOscillator(ep, br, enabled: true);
        o.Ep.Fit = o.Br.Fit = fit;
        return new(o, "Drude");
    }
}
