using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FilmSense.Sdk;

/// <summary>The depth profile of a graded layer's index change (see <see cref="ModelLayer.Grade(double, double, GradeShape, bool)"/>).</summary>
public enum GradeShape
{
    /// <summary>Straight line from the top value to the bottom value.</summary>
    Linear = 0,
    /// <summary>Exponential (fittable Rate): fast near the top, leveling off toward the bottom.</summary>
    Exponential = 1,
    /// <summary>Power law (fittable Power): slow near the top, fast near the bottom (2 = parabolic).</summary>
    Parabolic = 2,
    /// <summary>S-curve (fittable Steepness): gentle at both interfaces, fastest mid-layer.</summary>
    SCurve = 3,
}

/// <summary>
/// A layer of a <see cref="FilmModel"/>, live: changes go straight into the model. Layers are numbered as in FS Studio:
/// the substrate 0, the films on it 1, 2, … upward (a top roughness layer last), the backside films −1, −2, … outward.
/// <para>Parameters are named by their key within the layer, as listed by <see cref="Parameters"/>: <c>Thickness</c>,
/// <c>A</c>, <c>B</c> (Cauchy), <c>n633</c> (Cauchy FS), <c>Einf</c>, <c>Osc0.Amp</c>, <c>Osc0.En</c> (oscillators),
/// <c>Frac2</c> (an EMA's % of material 2), <c>Inhomog</c>, <c>GradTop</c>, <c>GradBot</c> (grading), or by the
/// name FS Studio shows (<c>%Mat2</c>), or by the model-wide key (<c>A.Layer1</c>).</para>
/// </summary>
public sealed class ModelLayer
{
    private readonly FilmModel _owner;
    internal LayerModel Layer { get; }

    internal ModelLayer(FilmModel owner, LayerModel layer)
    {
        _owner = owner;
        Layer = layer;
    }

    private ModelObject M => _owner.Model;

    /// <summary>The layer's number: 0 the substrate, 1, 2, … the films upward, −1, −2, … the backside films outward.
    /// Inserting or removing a layer below this one changes it.</summary>
    public int Number
    {
        get
        {
            int i = M.Layers.IndexOf(Layer);
            if (i >= 0) return i - Math.Max(0, M.Layers.FindIndex(l => l.IsSubstrate));
            int b = M.BacksideLayers.IndexOf(Layer);
            if (b >= 0) return -(b + 1);
            throw new InvalidOperationException("The layer is no longer in the model.");
        }
    }

    /// <summary>The layer's name (FS Studio shows it in the layer stack).</summary>
    public string Name
    {
        get => Layer.Name ?? "";
        set { Layer.Name = value; _owner.NotifyChanged(); }
    }

    public bool IsSubstrate => Layer.IsSubstrate;
    public bool IsRoughness => Layer.Material is EMAModel { IsRoughness: true };
    public bool IsBackside => M.BacksideLayers.Contains(Layer);

    /// <summary>"Substrate", "Film", "Roughness" or "Backside film".</summary>
    public string Kind => IsSubstrate ? "Substrate" : IsRoughness ? "Roughness" : IsBackside ? "Backside film" : "Film";

    /// <summary>The kind of material: "Cauchy", "Cauchy FS", "Oscillator", "EMA", "Tabulated", "B-Spline", …
    /// ("Graded …" for a graded layer).</summary>
    public string MaterialKind => Describe(Layer.Material);

    /// <summary>The thickness in nm (for the substrate: its physical thickness, used only with backside reflection).</summary>
    public double Thickness
    {
        get => Layer.Thickness?.Value ?? double.NaN;
        set { Layer.Thickness.Value = value; _owner.NotifyChanged(); }
    }

    /// <summary>Whether the fit varies the thickness.</summary>
    public bool FitThickness
    {
        get => Layer.Thickness?.Fit ?? false;
        set { Layer.Thickness.Fit = value; _owner.NotifyChanged(); }
    }

    /// <summary>The color of the layer's stripe in the layer stack and the diagram, "#RRGGBB".</summary>
    public string Color
    {
        get => Layer.LayerColor ?? "";
        set { Layer.LayerColor = value; _owner.NotifyChanged(); }
    }

    /// <summary>This layer's parameters (thickness, grading, material), with model-wide keys (<c>A.Layer1</c>).</summary>
    public IReadOnlyList<ModelParameter> Parameters => Own().Select(p => FilmModel.ToRecord(M, p)).ToList();

    /// <summary>One parameter of this layer (see the class notes for names).</summary>
    public ModelParameter Parameter(string name) => FilmModel.ToRecord(M, Find(name));

    /// <summary>Sets a parameter's value and, optionally, whether the fit varies it.</summary>
    public ModelLayer Set(string name, double value, bool? fit = null)
    {
        var p = Find(name).Ref;
        p.Value = value;
        if (fit is { } f) p.Fit = f;
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>Lets the fit vary these parameters.</summary>
    public ModelLayer Fit(params string[] names)
    {
        foreach (var n in names) Find(n).Ref.Fit = true;
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>Holds these parameters fixed (none given: every parameter of the layer, thickness included).</summary>
    public ModelLayer Fix(params string[] names)
    {
        if (names.Length == 0) foreach (var p in Own()) p.Ref.Fit = false;
        foreach (var n in names) Find(n).Ref.Fit = false;
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>For a layer of a model opened from an FS-1 model file whose layer file was not found: the file it named
    /// (the layer holds a placeholder until <see cref="SetMaterial"/>); null otherwise.</summary>
    public string? MissingMaterialFile => Layer.MissingMaterial;

    /// <summary>
    /// Saves the layer's material as a layer file that <see cref="Material.FromFile"/> (and FS Studio) opens. A
    /// dispersion model is saved with its parameters; a tabulated material (or, with <paramref name="tabulateAt"/>, any
    /// material) as n,k at those wavelengths (nm).
    /// </summary>
    public void SaveMaterial(string path, IReadOnlyList<double>? tabulateAt = null)
    {
        Guard.Enter();
        if (IsRoughness) throw new InvalidOperationException("The roughness layer mixes the layer below it with void; it has no material of its own to save.");
        var mat = Layer.Material;
        if (tabulateAt is { Count: > 0 })
            MaterialFileWriter.SaveTabulated(mat, tabulateAt.ToArray(), Name, path);
        else if (mat is TabulatedModel tab)
        {
            // its own wavelengths when they are in nm, else a 200–2000 nm grid
            var own = tab.Params?.Wavelengths;
            double[] wl = own is { Count: > 0 } && string.Equals(tab.Params!.Units, "nm", StringComparison.OrdinalIgnoreCase)
                ? own.ToArray() : Enumerable.Range(0, 361).Select(i => 200.0 + 5 * i).ToArray();
            MaterialFileWriter.SaveTabulated(mat, wl, Name, path);
        }
        else
            MaterialFileWriter.SaveParameterized(mat, path);
    }

    /// <summary>Replaces the layer's material (and takes its name); thickness and color stay. Grading is removed.</summary>
    public ModelLayer SetMaterial(Material material)
    {
        if (IsRoughness) throw new InvalidOperationException("The roughness layer mixes the layer below it with void; it has no material of its own.");
        Layer.Material = material.Copy();
        Layer.Name = material.Name;
        LayerFactory.RecalculateLayerIndices(M);
        _owner.NotifyChanged();
        return this;
    }

    // ---- grading --------------------------------------------------------------------------------------------------

    /// <summary>True when the layer's index varies with depth.</summary>
    public bool IsGraded => Layer.Material is GradedModel;

    /// <summary>
    /// Grades the layer linearly: its index runs from +<paramref name="percent"/>/2 % at the top to −percent/2 % at the
    /// bottom of the depth-averaged index (positive: higher index at the top). Key <c>Inhomog</c>.
    /// </summary>
    public ModelLayer Grade(double percent, bool fit = true)
    {
        var g = Graded();
        g.Type = GradeType.Linear;
        g.Inhomogeneity.Value = percent;
        g.Inhomogeneity.Fit = fit;
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>
    /// Grades the layer with independent index changes at its top and bottom (percent of the layer's index), blended
    /// through the layer by <paramref name="shape"/>. Keys <c>GradTop</c>, <c>GradBot</c>, and <c>GradShape</c> for a
    /// shape with a parameter.
    /// </summary>
    public ModelLayer Grade(double topPercent, double bottomPercent, GradeShape shape = GradeShape.Linear, bool fit = true)
    {
        var g = Graded();
        g.Type = GradeType.Standard;
        g.Profile = (GradeProfile)(int)shape;
        g.TopPercent.Value = topPercent;
        g.BottomPercent.Value = bottomPercent;
        g.TopPercent.Fit = g.BottomPercent.Fit = fit;
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>Makes the layer uniform again (keeps its material).</summary>
    public ModelLayer RemoveGrading()
    {
        if (Layer.Material is GradedModel g) Layer.Material = g.Inner;
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>The layer's parameters grouped as FS Studio shows them when the layer is open (the material, an
    /// oscillator layer's background and each oscillator, an EMA's materials and mix, the gradient).</summary>
    public IReadOnlyList<ParameterGroup> Groups => LayerGroups.Build(M, Layer, Number);

    /// <summary>For a graded layer, the shading of its color stripe from top to bottom (−1 lighter: lower index, +1
    /// darker: higher index), as FS Studio draws it; null for a uniform layer.</summary>
    public IReadOnlyList<double>? GradeShades => LayerGroups.GradeShades(Layer.Material);

    // ---- oscillators ------------------------------------------------------------------------------------------------

    /// <summary>The oscillator material of this layer (also inside a grading), or null.</summary>
    private OscillatorModel? Oscillators => Layer.Material switch
    {
        OscillatorModel o => o,
        GradedModel { Inner: OscillatorModel go } => go,
        _ => null,
    };

    /// <summary>True when the layer's material is a sum of oscillators.</summary>
    public bool HasOscillators => Oscillators != null;

    /// <summary>Adds an oscillator to an oscillator layer (keys <c>Osc{n}.Amp</c>, …).</summary>
    public ModelLayer AddOscillator(Oscillator oscillator)
    {
        var o = Oscillators ?? throw new InvalidOperationException($"Layer {Number} ({Name}) is not an oscillator layer.");
        o.Params.Oscillators.Add(oscillator.Model.Clone());
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>Removes oscillator <paramref name="index"/> (0 = the first).</summary>
    public ModelLayer RemoveOscillator(int index)
    {
        var o = Oscillators ?? throw new InvalidOperationException($"Layer {Number} ({Name}) is not an oscillator layer.");
        o.Params.Oscillators.RemoveAt(index);
        _owner.NotifyChanged();
        return this;
    }

    /// <summary>Switches oscillator <paramref name="index"/> on or off (off: no effect on the model, never fitted).</summary>
    public ModelLayer SetOscillatorEnabled(int index, bool enabled)
    {
        var o = Oscillators ?? throw new InvalidOperationException($"Layer {Number} ({Name}) is not an oscillator layer.");
        o.Params.Oscillators[index].Enabled = enabled;
        _owner.NotifyChanged();
        return this;
    }

    public override string ToString() => $"Layer {Number}: {Name}" + (IsSubstrate ? "" : $" ({Thickness:G6} nm)");

    /// <summary>Two handles are equal when they refer to the same layer (its number may change; it stays the same layer).</summary>
    public override bool Equals(object? obj) => obj is ModelLayer other && ReferenceEquals(other.Layer, Layer);

    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Layer);

    // ---------------------------------------------------------------------------------------------------------------

    private GradedModel Graded()
    {
        if (IsSubstrate || IsRoughness || IsBackside)
            throw new InvalidOperationException("Only a film on the front of the substrate can be graded.");
        if (Layer.Material is GradedModel g) return g;
        var graded = new GradedModel(Layer.Material);
        Layer.Material = graded;
        return graded;
    }

    /// <summary>This layer's parameters in the fitter's order (only the active grade type's knobs).</summary>
    private List<FitParameter> Own()
    {
        int idx = M.Layers.IndexOf(Layer);
        if (idx < 0) idx = M.Layers.Count + M.BacksideLayers.IndexOf(Layer);
        var g = Layer.Material as GradedModel;
        return Optimize.CollectAllParamsForModel(M).Values
            .Where(p => p.LayerIndex == idx)
            .Where(p => g == null || (g.Type == GradeType.Standard ? p.ParamKey != "Inhomog" : p.ParamKey is not ("GradTop" or "GradBot" or "GradShape")))
            .ToList();
    }

    private FitParameter Find(string name)
    {
        var own = Own();
        var hit = own.FirstOrDefault(p => string.Equals(p.ParamKey, name, StringComparison.OrdinalIgnoreCase))
                  ?? own.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                  ?? own.FirstOrDefault(p => string.Equals(p.Ref.Name, name, StringComparison.OrdinalIgnoreCase));
        return hit ?? throw new KeyNotFoundException(
            $"Layer {Number} ({Name}) has no parameter \"{name}\". It has: {string.Join(", ", own.Select(p => p.ParamKey))}.");
    }

    internal static string Describe(IMaterialModel? m) => m switch
    {
        GradedModel g => "Graded " + Describe(g.Inner),
        CauchyModel => "Cauchy",
        CauchyFsModel => "Cauchy FS",
        OscillatorModel => "Oscillator",
        EMAModel { IsRoughness: true } => "Roughness",
        EMAModel { IsInterfacialLayer: true } => "Interfacial",
        EMAModel => "EMA",
        TabulatedModel => "Tabulated",
        BSplineModel => "B-Spline",
        UniaxialModel { Biaxial: true } => "Biaxial",
        UniaxialModel => "Uniaxial",
        VoidModel => "Void",
        CoupledModel => "Coupled",
        null => "",
        _ => m.GetType().Name.Replace("Model", ""),
    };
}
