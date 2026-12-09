using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;
using FilmSenseStudio.Optimization;

namespace FilmSense.Sdk;

/// <summary>What a <see cref="ParameterGroup"/> holds.</summary>
public enum ParameterGroupKind
{
    /// <summary>A material's own parameters (Cauchy, Cauchy FS, a B-spline, …).</summary>
    Material,
    /// <summary>An oscillator layer's real-part background (ε∞, UV and IR poles).</summary>
    Background,
    /// <summary>The "Imaginary Component, ε₂" header over an oscillator layer's oscillators (no parameters).</summary>
    OscillatorHeader,
    /// <summary>One oscillator.</summary>
    Oscillator,
    /// <summary>An EMA layer's mix (% of material 2, depolarization).</summary>
    Mix,
    /// <summary>One material of an EMA layer.</summary>
    MixMaterial,
    /// <summary>A graded layer's gradient.</summary>
    Gradient,
    /// <summary>A tabulated material (no parameters).</summary>
    Tabulated,
}

/// <summary>A parameter as FS Studio labels it in the open layer ("ε∞", "Amp.1", "%Mat2").</summary>
public sealed record LabeledParameter(string Label, ModelParameter Parameter);

/// <summary>
/// A group of a layer's parameters, as FS Studio shows them when the layer is open: a title, an accent color for an
/// oscillator, and the parameters on their lines (Cauchy: A B C, then kAmp Exp Eg).
/// </summary>
public sealed record ParameterGroup(string Title, ParameterGroupKind Kind, string? AccentColor, int? OscillatorIndex,
    bool Enabled, IReadOnlyList<IReadOnlyList<LabeledParameter>> Lines)
{
    /// <summary>Every parameter of the group, line after line.</summary>
    public IEnumerable<LabeledParameter> Parameters => Lines.SelectMany(l => l);
}

/// <summary>Builds a layer's groups the way FS Studio's layer editor does.</summary>
internal static class LayerGroups
{
    /// <summary>Distinct accent colors per oscillator (FS Studio's palette).</summary>
    internal static readonly string[] OscillatorPalette =
        { "#4F8DF7", "#49B675", "#E0913A", "#B066D9", "#D9596B", "#2BB3B3", "#C9A227", "#E066B0" };

    public static List<ParameterGroup> Build(ModelObject m, LayerModel layer, int number)
    {
        var byRef = new Dictionary<Parameter, FitParameter>(ReferenceEqualityComparer.Instance);
        foreach (var fp in Optimize.CollectAllParamsForModel(m).Values) byRef.TryAdd(fp.Ref, fp);
        LabeledParameter P(Parameter p, string label) =>
            new(label, byRef.TryGetValue(p, out var fp) ? FilmModel.ToRecord(m, fp)
                : new ModelParameter("", p.Name, p.Value, p.Fit, p.Min, p.Max, p.Unit ?? "", number));

        var groups = new List<ParameterGroup>();
        var mat = layer.Material;
        switch (mat)
        {
            case EMAModel { IsRoughness: true }:
                break;
            case OscillatorModel osc:
                AddOscillatorGroups(osc, groups, P);
                break;
            case EMAModel { IsInterfacialLayer: true, Params.Constituents.Count: 2 } interfacial:
                // its one parameter: the layers directly below and above are what it mixes
                groups.Add(new ParameterGroup("Interfacial", ParameterGroupKind.Mix, null, null, true,
                    new[] { new List<LabeledParameter> { P(interfacial.Params.Constituents[1].Fraction, "%Mix") } }));
                break;
            case EMAModel ema:
            {
                var parts = ema.Params.Constituents;
                for (int i = 0; i < parts.Count; i++)
                {
                    var c = parts[i];
                    string kind = !string.IsNullOrWhiteSpace(c.DisplayLabel) ? c.DisplayLabel
                        : c.IsVoid ? "Void" : c.CoupledLayerIndex >= 0 ? "Coupled" : c.Material is null ? "(blank)"
                        : ModelLayer.Describe(c.Material);
                    groups.Add(new ParameterGroup($"Material {i + 1}: {kind}", ParameterGroupKind.MixMaterial, null, null, true,
                        c.Material is null ? Array.Empty<IReadOnlyList<LabeledParameter>>() : Lines(c.Material, P)));
                }
                var mix = new List<LabeledParameter>();
                if (parts.Count >= 2 && parts[1].Fraction is { } frac) mix.Add(P(frac, "%Mat2"));
                if (ema.Method == EMAMethod.Bruggeman && ema.Params.Depol is { } depol) mix.Add(P(depol, "Depol"));
                groups.Add(new ParameterGroup($"EMA ({MethodLabel(ema.Method)})", ParameterGroupKind.Mix, null, null, true, new[] { mix }));
                break;
            }
            case GradedModel g:
            {
                if (g.Inner is OscillatorModel go) AddOscillatorGroups(go, groups, P);
                else groups.Add(new ParameterGroup(ModelLayer.Describe(g.Inner), KindOf(g.Inner), null, null, true, Lines(g.Inner, P)));
                var grad = g.Type == GradeType.Standard
                    ? new List<LabeledParameter> { P(g.TopPercent, "Top %"), P(g.BottomPercent, "Bottom %") }
                    : new List<LabeledParameter> { P(g.Inhomogeneity, "%Inhomog") };
                if (g.Type == GradeType.Standard && g.ActiveShapeParam is { } shape) grad.Add(P(shape, shape.Name));
                groups.Add(new ParameterGroup(g.Type == GradeType.Standard ? $"Gradient: Standard ({GradeProfileNames.Label(g.Profile)})" : "Gradient: Linear",
                    ParameterGroupKind.Gradient, null, null, true, new[] { grad }));
                break;
            }
            default:
                groups.Add(new ParameterGroup(ModelLayer.Describe(mat), KindOf(mat), null, null, true, Lines(mat, P)));
                break;
        }
        return groups;
    }

    private static void AddOscillatorGroups(OscillatorModel osc, List<ParameterGroup> groups, Func<Parameter, string, LabeledParameter> P)
    {
        var bg = osc.Params.Background;
        groups.Add(new ParameterGroup("Real Component, ε₁", ParameterGroupKind.Background, null, null, true, new[]
        {
            (IReadOnlyList<LabeledParameter>)new[] { P(bg.Einf, "ε∞") },
            new[] { P(bg.UVAmp, "UV Amp."), P(bg.UVEn, "UV En.") },
            new[] { P(bg.IRAmp, "IR Amp.") },
        }));
        groups.Add(new ParameterGroup("Imaginary Component, ε₂", ParameterGroupKind.OscillatorHeader, null, null, true,
            Array.Empty<IReadOnlyList<LabeledParameter>>()));
        for (int i = 0; i < osc.Params.Oscillators.Count; i++)
        {
            var o = osc.Params.Oscillators[i];
            int n = i + 1;
            string name = new(o.Label.Where(char.IsLetterOrDigit).ToArray());
            groups.Add(new ParameterGroup($"{name}-{n}", ParameterGroupKind.Oscillator, OscillatorPalette[i % OscillatorPalette.Length], i, o.Enabled,
                new[] { (IReadOnlyList<LabeledParameter>)o.Parameters.Select(p => P(p, $"{p.Name}.{n}")).ToList() }));
        }
    }

    /// <summary>A plain material's parameters on FS Studio's lines (a new line at Cauchy kAmp / Cauchy FS k633).</summary>
    private static IReadOnlyList<IReadOnlyList<LabeledParameter>> Lines(IMaterialModel mat, Func<Parameter, string, LabeledParameter> P)
    {
        var lines = new List<List<LabeledParameter>> { new() };
        foreach (var (p, label) in LayerFactory.GetEditableParameterRows(mat))
        {
            bool starts = (mat is CauchyModel c && ReferenceEquals(p, c.Params.kAmp)) || (mat is CauchyFsModel f && ReferenceEquals(p, f.Params.K633));
            if (starts && lines[^1].Count > 0) lines.Add(new());
            lines[^1].Add(P(p, label));
        }
        return lines.Where(l => l.Count > 0).Cast<IReadOnlyList<LabeledParameter>>().ToList();
    }

    private static ParameterGroupKind KindOf(IMaterialModel? m) => m is TabulatedModel or VoidModel or CoupledModel or null
        ? ParameterGroupKind.Tabulated : ParameterGroupKind.Material;

    private static string MethodLabel(EMAMethod m) => m switch
    {
        EMAMethod.MaxwellGarnett => "Maxwell Garnett",
        EMAMethod.Looyenga => "Looyenga",
        EMAMethod.Linear => "Linear",
        _ => "Bruggeman",
    };

    /// <summary>A graded layer's strip shading, top to bottom (−1 lighter … +1 darker), as FS Studio draws it.</summary>
    public static double[]? GradeShades(IMaterialModel? material)
    {
        if (material is not GradedModel g) return null;
        const int n = 17;
        const double fullScale = 10.0, minSpan = 0.35;
        var pct = new double[n];
        for (int i = 0; i < n; i++)
        {
            double x = i / (double)(n - 1);
            pct[i] = g.Type == GradeType.Linear ? g.Inhomogeneity.Value * (0.5 - x) : g.PercentAtDepthFraction(x);
        }
        var shade = pct.Select(p => Math.Clamp(p / fullScale, -1, 1)).ToArray();
        if (shade.Max() - shade.Min() < minSpan)
        {
            double lo = pct.Min(), hi = pct.Max(), mid = (shade.Max() + shade.Min()) / 2;
            for (int i = 0; i < n; i++)
            {
                double rel = hi - lo < 1e-9 ? 0.5 - i / (double)(n - 1) : (pct[i] - (lo + hi) / 2) / (hi - lo);
                shade[i] = Math.Clamp(mid + rel * minSpan, -1, 1);
            }
        }
        return shade;
    }
}
