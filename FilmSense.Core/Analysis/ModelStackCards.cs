#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// The model stack as the Analysis panel shows it, as the content of a picture of it: the roughness slot and the
/// layers, top first, each with its name, its place and kind ("Layer 2: Graded"), its colour strip (shaded through a
/// graded layer) and its thickness, and under each layer its parameters in the groups and lines the panel gives them
/// when the layer is open; then the model options that are on (but for the LED bandwidth correction, which nearly
/// every model has). Values read as the panel prints them, and each says whether it is fit. The panel's live controls
/// (the roughness switch, the Options button, the number boxes) have no place in a picture; what they say is here as
/// content.
/// Used by the Analysis panel's Copy Model Image and by the SDK's model picture, which both draw it in the panel's
/// look (<see cref="Palette"/>), as cards with nothing behind them.
/// </summary>
public static class ModelStackCards
{
    /// <summary>A value as the panel prints it. <see cref="Fit"/>: it carries the fit star and is semibold.
    /// <see cref="Msa"/>: a multi-sample value (a second star; faint stars when it is not fit).
    /// <see cref="Coupled"/>: it follows another parameter (the link mark).</summary>
    public sealed record Value(string Label, string Text, bool Fit, bool Msa = false, bool Coupled = false);

    /// <summary>How the panel heads a group of an open layer's parameters.</summary>
    public enum Heading
    {
        /// <summary>No heading: a material's own parameters.</summary>
        None,

        /// <summary>A plain heading: "Real Component, ε₁".</summary>
        Plain,

        /// <summary>A heading the panel shows as a link, because a click on it opens a choice there: "Gradient: Linear",
        /// "Cauchy XY", "EMA (Bruggeman)".</summary>
        Link,

        /// <summary>One oscillator: a small heading in the oscillator's colour, with a bar of that colour beside its
        /// parameters.</summary>
        Oscillator,
    }

    /// <summary>
    /// A group of an open layer's parameters, on its lines. <see cref="AccentHex"/>: an oscillator's colour.
    /// <see cref="Enabled"/>: false for an oscillator that is switched off (drawn faint). <see cref="Wide"/>: the
    /// group's names are long, so its columns are wider (a gradient). <see cref="Note"/>: plain text after the values
    /// (what a control of the open layer says: a spline's nodes, the roughness's thickness approach).
    /// </summary>
    public sealed record Group(Heading Heading, string Title, string? AccentHex, bool Enabled, bool Wide,
        IReadOnlyList<IReadOnlyList<Value>> Lines, string? Note)
    {
        /// <summary>The panel has its fold arrow before this group's heading (a headed group with values), so the
        /// heading starts after the arrow's place.</summary>
        public bool Folds { get; init; } = Heading != Heading.None && Lines.Count > 0;
    }

    /// <summary>
    /// A layer's row. <see cref="Missing"/>: the subtitle says the layer's file was not found (drawn as an error).
    /// <see cref="Shades"/>: a graded layer's strip from top to bottom, −1 (toward white: a lower index there) to +1
    /// (toward a darker colour). <see cref="Thickness"/>: null where the panel shows none (the substrate, unless its
    /// thickness counts). <see cref="Slot"/>: the roughness layer in the slot above the list.
    /// </summary>
    public sealed record Card(string Name, string Subtitle, bool Missing, string ColorHex, IReadOnlyList<double>? Shades,
        Value? Thickness, IReadOnlyList<Group> Groups, bool Slot);

    /// <summary>One line of a model option's card: its name, and its value where it has one.</summary>
    public sealed record OptionLine(string Title, Value? Value);

    /// <summary>A model option that is on, as its card under the layers.</summary>
    public sealed record Option(IReadOnlyList<OptionLine> Lines);

    public sealed record Stack(IReadOnlyList<Card> Cards, IReadOnlyList<Option> Options);

    /// <summary>
    /// The colours of the Analysis panel's model view on a theme, for a picture of it. A picture has no panel behind
    /// it: only its cards are drawn (the layer rows and the option cards), and what is around and between them is left
    /// clear. So every card has the solid colour it shows in the panel while the panel is in use (the panel's colour
    /// with the card's shade over it), and the picture reads the same on a white page and on a dark slide. Colours are
    /// "#RRGGBB"; an opacity lays a colour over what is behind it.
    /// </summary>
    /// <param name="Ink">Text: white on the dark theme, black on the light one.</param>
    /// <param name="Primary">Opacity of the main text (names, fitted values).</param>
    /// <param name="Secondary">Opacity of secondary text (a row's second line, parameter names, values that are not fit).</param>
    /// <param name="RowEven">The 1st, 3rd, … layer row, and the roughness slot.</param>
    /// <param name="RowOdd">The 2nd, 4th, … layer row.</param>
    /// <param name="Option">An option's card.</param>
    /// <param name="Inset">The fill of the card in a layer's row that holds its parameters.</param>
    /// <param name="InsetOpacity">Its opacity, over the row.</param>
    /// <param name="StrokeOpacity">Opacity of a card's outline (black on both themes), over the card.</param>
    /// <param name="Accent">The fit star.</param>
    /// <param name="Link">A heading shown as a link.</param>
    /// <param name="Error">A missing layer file.</param>
    public sealed record Palette(string Ink, double Primary, double Secondary,
        string RowEven, string RowOdd, string Option, string Inset, double InsetOpacity, double StrokeOpacity,
        string Accent, string Link, string Error)
    {
        /// <summary>The light theme: dark text on light cards. The look of a picture that leaves the app, for a page,
        /// a slide or print. (The panel is white; its rows are black at 0x0B and 0x05 over it, an option's card
        /// #F6F6F6 at half strength.)</summary>
        public static Palette Light { get; } = new("#000000", 0xE4 / 255.0, 0x9E / 255.0,
            "#F4F4F4", "#FAFAFA", "#FAFAFA", "#F6F6F6", 0x80 / 255.0, 0x0F / 255.0, "#C62828", "#003E92", "#C42B1C");

        /// <summary>The dark theme, FS Studio's default: light text on dark cards. (The panel in use is #383838; its
        /// rows are white at 0x12 and 0x08 over it, an option's card white at 0x08.)</summary>
        public static Palette Dark { get; } = new("#FFFFFF", 1.0, 0xC5 / 255.0,
            "#464646", "#3E3E3E", "#3E3E3E", "#FFFFFF", 0x08 / 255.0, 0x19 / 255.0, "#FF5A52", "#99EBFF", "#FF99A4");
    }

    /// <summary>Distinct colours per oscillator, as in the layer editor (they cycle for many oscillators).</summary>
    private static readonly string[] OscillatorPalette =
        { "#4F8DF7", "#49B675", "#E0913A", "#B066D9", "#D9596B", "#2BB3B3", "#C9A227", "#E066B0" };

    /// <summary>
    /// The model's cards and options. <paramref name="significantDigits"/>: null prints values as the panel does (five
    /// significant figures, a thickness to 0.01 nm in the user's thickness unit); a number rounds every value and
    /// thickness to that many significant digits instead.
    /// </summary>
    public static Stack Build(ModelObject model, int? significantDigits = null)
    {
        Func<double, string> number = significantDigits is { } digits
            ? v => v.ToString("G" + Math.Max(1, digits), CultureInfo.InvariantCulture)
            : FormatValue;
        Value Of(Parameter p, string label) => new(label, number(p.Value), p.Fit, p.IsMSA, !string.IsNullOrEmpty(p.CoupledTo));
        Value Thickness(LayerModel layer) =>
            Of(layer.Thickness, "") with
            {
                Text = significantDigits is null
                    ? layer.IsSubstrate ? UnitConverter.FormatSubstrateThickness(layer.Thickness.Value) : UnitConverter.FormatLayerThickness(layer.Thickness.Value)
                    : number(layer.Thickness.Value) + " nm",
            };

        var cards = new List<Card>();
        // The roughness's thickness approach is a list in the open roughness layer. Standard (the roughness adds on
        // top) is the plain reading of the stack; Stealing changes what the thickness of the film below means, so a
        // picture says it, under the roughness it belongs to (the topmost one).
        bool stealing = model.RoughnessStealingEnabled ?? AnalysisSettings.Current.RoughnessStealing;
        // top to bottom: the topmost film first, the substrate last (Layers[0] is the substrate)
        for (int i = model.Layers.Count - 1; i >= 0; i--)
        {
            var layer = model.Layers[i];
            bool roughness = layer.Material is EMAModel { IsRoughness: true };
            // the substrate's thickness shows once it counts: with backside reflection on
            Value? thickness = layer.Thickness is null || (layer.IsSubstrate && !model.IncludeBacksideReflection) ? null : Thickness(layer);
            string subtitle = layer.IsSubstrate ? $"Substrate: {KindLabel(layer.Material)}"
                : roughness ? RoughnessMix(layer.Material)
                : $"Layer {layer.Index}: {KindLabel(layer.Material)}";
            var card = CardOf(layer, subtitle, thickness, slot: roughness && !layer.IsSubstrate && i == model.Layers.Count - 1, Of);
            if (roughness && stealing)
            {
                card = card with { Groups = new[] { Remark("Thickness approach: Stealing") } };
                stealing = false;
            }

            cards.Add(card);
        }

        // backside films below the substrate, from the substrate outward (layers −1, −2, …)
        for (int i = 0; i < model.BacksideLayers.Count; i++)
        {
            var layer = model.BacksideLayers[i];
            cards.Add(CardOf(layer, $"Layer {-(i + 1)}: {KindLabel(layer.Material)}", layer.Thickness is null ? null : Thickness(layer), slot: false, Of));
        }

        return new Stack(cards, Options(model, Of));
    }

    /// <summary>A value as the open layer prints it: five significant figures, trailing zeros dropped.</summary>
    public static string FormatValue(double v)
    {
        if (!double.IsFinite(v)) return "-";
        double a = Math.Abs(v);
        if (a == 0) return "0";
        if (a >= 1e5 || a < 1e-3) return v.ToString("0.####E+0", CultureInfo.InvariantCulture);
        int decimals = Math.Clamp(4 - (int)Math.Floor(Math.Log10(a)), 0, 7);
        return v.ToString(decimals == 0 ? "0" : "0." + new string('#', decimals), CultureInfo.InvariantCulture);
    }

    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A group that is one line of plain text.</summary>
    private static Group Remark(string text) => new(Heading.None, "", null, true, false, Array.Empty<IReadOnlyList<Value>>(), text);

    private static Card CardOf(LayerModel layer, string subtitle, Value? thickness, bool slot, Func<Parameter, string, Value> of)
    {
        bool missing = layer.MissingMaterial != null;
        // the slot is labelled "Roughness", whatever the layer is named
        return new Card(slot ? "Roughness" : layer.Name ?? "", missing ? $"Layer file not found: {layer.MissingMaterial}" : subtitle, missing,
            layer.LayerColor ?? "#6E7681", GradeShades(layer.Material), thickness, Groups(layer.Material, of), slot);
    }

    /// <summary>The kind of material on a row's second line.</summary>
    private static string KindLabel(IMaterialModel? material) => material switch
    {
        // a coupled layer says what it follows, which the panel leaves to the layer's menu
        CoupledModel { TargetLayerIndex: >= 0 } c => c.TargetSampleIndex >= 0
            ? $"Coupled to sample {c.TargetSampleIndex + 1}, layer {c.TargetLayerIndex}"
            : $"Coupled to layer {c.TargetLayerIndex}",
        EMAModel { IsInterfacialLayer: true } => "Interfacial",
        UniaxialModel { Biaxial: true } => "Biaxial",
        _ => material?.MaterialType switch
        {
            MaterialType.Cauchy => "Cauchy",
            MaterialType.CauchyFS => "Cauchy FS",
            MaterialType.Oscillator => "Oscillator",
            MaterialType.Tabulated => "Tabulated",
            MaterialType.EMA => "EMA",
            MaterialType.Void => "Void",
            MaterialType.Coupled => "Coupled",
            MaterialType.Uniaxial => "Uniaxial",
            MaterialType.Graded => "Graded",
            MaterialType.BSpline => "B-Spline",
            _ => material?.DisplayName ?? "Material",
        },
    };

    /// <summary>The roughness row's second line: its mix of the layer below and void, "EMA 50:50 with void".</summary>
    private static string RoughnessMix(IMaterialModel material)
    {
        var parts = (material as EMAModel)?.Params?.Constituents;
        double? film = parts?.FirstOrDefault(x => x is { IsVoid: false })?.Fraction?.Value;
        double? air = parts?.FirstOrDefault(x => x is { IsVoid: true })?.Fraction?.Value;
        if (film is not { } f || air is not { } v || f + v <= 0) return "EMA with void";
        double share = Math.Round(100 * f / (f + v));
        return $"EMA {share:0}:{100 - share:0} with void";
    }

    /// <summary>
    /// A layer's parameters as the open layer groups them. An oscillator layer: the real part's terms, then each
    /// oscillator on its own, its parameters numbered after it (Amp.1, En.1). A graded layer: its material's groups,
    /// then the gradient's. A layer of a library material has none.
    /// </summary>
    private static List<Group> Groups(IMaterialModel? material, Func<Parameter, string, Value> of)
    {
        var groups = new List<Group>();
        switch (material)
        {
            case EMAModel { IsRoughness: true }:
                break;

            case UniaxialModel u:
                groups.Add(Plain(u.MaterialXY, $"{KindLabel(u.MaterialXY)} {(u.Biaxial ? "X" : "XY")}", of));
                if (u.DifferenceMode)
                {
                    if (u.Biaxial)
                        groups.Add(new Group(Heading.Plain, "Difference Y (dAy, dBy, dCy)", null, true, false,
                            new[] { new[] { of(u.DiffYA, "dAy"), of(u.DiffYB, "dBy"), of(u.DiffYC, "dCy") } }, null));
                    groups.Add(new Group(Heading.Plain, "Difference Z (dA, dB, dC)", null, true, false,
                        new[] { new[] { of(u.DiffA, "dA"), of(u.DiffB, "dB"), of(u.DiffC, "dC") } }, null));
                }
                else
                {
                    if (u.Biaxial && u.MaterialY != null) groups.Add(Plain(u.MaterialY, $"{KindLabel(u.MaterialY)} Y", of));
                    groups.Add(Plain(u.MaterialZ, $"{KindLabel(u.MaterialZ)} Z", of));
                }

                // the orientation, once it is in use: an optic axis along the surface normal is the model's first form
                if (u.NeedsFullMatrix || u.Phi.Fit || u.Theta.Fit)
                    groups.Add(new Group(Heading.Plain, "Orientation (deg)", null, true, false,
                        new[]
                        {
                            u.Biaxial ? new[] { of(u.Phi, "Phi"), of(u.Theta, "Theta"), of(u.Psi, "Psi") }
                                : new[] { of(u.Phi, "Phi"), of(u.Theta, "Theta") },
                        }, null));
                break;

            case OscillatorModel oscillators:
                AddOscillators(oscillators, groups, of);
                break;

            case EMAModel { IsInterfacialLayer: true } interfacial:
                groups.Add(Plain(interfacial, "", of));   // its one parameter, %Mix: the neighbors are the materials
                break;

            case EMAModel ema:
            {
                var parts = ema.Params.Constituents;
                for (int i = 0; i < parts.Count; i++)
                {
                    var c = parts[i];
                    string kind = !string.IsNullOrWhiteSpace(c.DisplayLabel) ? c.DisplayLabel
                        : c.IsVoid ? "Void"
                        : c.CoupledLayerIndex >= 0 ? "Coupled"
                        : c.Material is null ? "(blank)"
                        : KindLabel(c.Material);
                    groups.Add(c.Material is null
                        ? new Group(Heading.Link, $"Material {i + 1}: {kind}", null, true, false, Array.Empty<IReadOnlyList<Value>>(), null)
                        : Plain(c.Material, $"Material {i + 1}: {kind}", of));
                }

                // the mix reads best below the materials it blends; it is always open in the panel (no fold arrow)
                var mix = new List<Value>();
                if (parts.Count >= 2 && parts[1].Fraction is { } fraction) mix.Add(of(fraction, "%Mat2"));
                if (ema.Method == EMAMethod.Bruggeman && ema.Params.Depol is { } depol) mix.Add(of(depol, "Depol"));
                groups.Add(new Group(Heading.Link, $"EMA ({MethodLabel(ema.Method)})", null, true, false, new[] { mix }, null) { Folds = false });
                break;
            }

            case GradedModel graded:
            {
                // a graded oscillator layer keeps its oscillators apart, as an oscillator layer does: listed in one run
                // (as the open layer lists them) two oscillators' Br could not be told from each other in a picture
                if (graded.Inner is OscillatorModel inner) AddOscillators(inner, groups, of);
                else groups.Add(Plain(graded.Inner, "", of));

                var gradient = graded.Type == GradeType.Standard
                    ? new List<Value> { of(graded.TopPercent, "Top %"), of(graded.BottomPercent, "Bottom %") }
                    : new List<Value> { of(graded.Inhomogeneity, "%Inhomog") };
                if (graded.Type == GradeType.Standard && graded.ActiveShapeParam is { } shape) gradient.Add(of(shape, shape.Name));
                gradient.Add(of(graded.Slices, "Slices"));
                // the Standard gradient's shape is a list in the panel; in a picture it is part of the title
                string title = graded.Type == GradeType.Standard ? $"Gradient: Standard ({GradeProfileNames.Label(graded.Profile)})" : "Gradient: Linear";
                groups.Add(new Group(Heading.Link, title, null, true, true, new[] { gradient }, null));
                break;
            }

            case BSplineModel spline:
            {
                // the nodes, one value each, are for the layer editor; a picture says how many there are, how many
                // of them are fit, and what the layer's Kramers-Kronig box says
                var nodes = spline.Params.KkConsistent ? spline.Params.Eps2Nodes : spline.Params.Eps2Nodes.Concat(spline.Params.Eps1Nodes).ToList();
                int fit = nodes.Count(p => p.Fit);
                string note = $"{nodes.Count} spline nodes{(fit > 0 ? $" ({fit} fit)" : "")}, "
                    + (spline.Params.KkConsistent ? "Kramers-Kronig consistent" : "ε₁ and ε₂ independent");
                groups.Add(new Group(Heading.None, "", null, true, false, new[] { new[] { of(spline.Params.EpsInf, "EpsInf") } }, note));
                break;
            }

            case null:
                break;

            default:
            {
                var group = Plain(material, "", of);
                if (group.Lines.Count > 0) groups.Add(group);
                break;
            }
        }

        return groups;
    }

    /// <summary>A material's parameters on the open layer's lines (a new line at a Cauchy's kAmp, a Cauchy FS's k633),
    /// under a link heading when it has a title.</summary>
    private static Group Plain(IMaterialModel material, string title, Func<Parameter, string, Value> of)
    {
        var lines = new List<List<Value>> { new() };
        foreach (var (p, label) in LayerFactory.GetEditableParameterRows(material))
        {
            bool starts = (material is CauchyModel c && ReferenceEquals(p, c.Params.kAmp)) || (material is CauchyFsModel f && ReferenceEquals(p, f.Params.K633));
            if (starts && lines[^1].Count > 0) lines.Add(new());
            lines[^1].Add(of(p, label));
        }

        return new Group(title.Length > 0 ? Heading.Link : Heading.None, title, null, true, false,
            lines.Where(l => l.Count > 0).ToList(), null);
    }

    private static void AddOscillators(OscillatorModel model, List<Group> groups, Func<Parameter, string, Value> of)
    {
        var bg = model.Params.Background;
        groups.Add(new Group(Heading.Plain, "Real Component, ε₁", null, true, false, new[]
        {
            new[] { of(bg.Einf, "ε∞") },
            new[] { of(bg.UVAmp, "UV Amp."), of(bg.UVEn, "UV En.") },
            new[] { of(bg.IRAmp, "IR Amp.") },
        }, null));
        groups.Add(new Group(Heading.Plain, "Imaginary Component, ε₂", null, true, false, Array.Empty<IReadOnlyList<Value>>(), null));
        for (int i = 0; i < model.Params.Oscillators.Count; i++)
        {
            var oscillator = model.Params.Oscillators[i];
            int n = i + 1;
            // its type run together ("Tauc-Lorentz" → "TaucLorentz"), numbered after it
            string name = new((oscillator.Label ?? "Oscillator").Where(char.IsLetterOrDigit).ToArray());
            groups.Add(new Group(Heading.Oscillator, $"{name}-{n}", OscillatorPalette[i % OscillatorPalette.Length], oscillator.Enabled, false,
                new[] { oscillator.Parameters.Select(p => of(p, $"{p.Name}.{n}")).ToList() }, null));
        }
    }

    private static string MethodLabel(EMAMethod method) => method switch
    {
        EMAMethod.MaxwellGarnett => "Maxwell-Garnett",
        EMAMethod.Linear => "Linear",
        EMAMethod.Looyenga => "Looyenga",
        _ => "Bruggeman",
    };

    /// <summary>
    /// A graded layer's colour strip, top to bottom: a shade at evenly spaced depths. The bigger the index change, the
    /// stronger the shading; a grade too small to see (0 % included) still shows a faint gradient, in the direction of
    /// a positive grade, so a graded layer always reads as one. Null for any other layer.
    /// </summary>
    private static double[]? GradeShades(IMaterialModel? material)
    {
        if (material is not GradedModel g) return null;
        const int n = 17;
        const double fullScale = 10.0;   // % index change drawn at full strength
        const double minSpan = 0.35;     // the faintest gradient shown, top to bottom
        var pct = new double[n];
        for (int i = 0; i < n; i++)
        {
            double x = i / (double)(n - 1);   // depth fraction, 0 = top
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

    /// <summary>
    /// The model options that are on, in the panel's order, each with what its card holds. The LED bandwidth card is
    /// left out: the correction is on for practically every model of Film Sense data, so in a picture it says nothing.
    /// </summary>
    private static List<Option> Options(ModelObject model, Func<Parameter, string, Value> of)
    {
        var options = new List<Option>();
        void Add(params OptionLine[] lines) => options.Add(new Option(lines));
        OptionLine Line(string title, Parameter? p = null) => new(title, p is null ? null : of(p, ""));

        if (model.MuellerModeling) Add(Line("Mueller matrix modeling (4×4)"));
        if (model.ThicknessNonUniformityEnabled) Add(Line("Non-uniformity (%)", model.NonUniformityPercent));
        if (model.AngleSpreadEnabled) Add(Line("Angle spread (deg)", model.AngleSpreadDeg));
        if (model.IncludeBacksideReflection)
        {
            if (model.TransmissionEllipsometry) Add(Line("Backside collected (%)", model.BacksidePercent), Line("Transmission ellipsometry data"));
            else Add(Line("Backside collected (%)", model.BacksidePercent));
        }

        if (model.IncludeDepolarization) Add(Line("Depolarization included in fit"));
        // the angle offset has no switch of its own: it is on while it is in use
        if (model.AngleOffsetDeg is { } offset && (offset.Value != 0.0 || offset.Fit)) Add(Line("Angle offset (deg)", offset));
        // nor has the wavelength shift; its line names the wavelengths it applies to when they are not all
        if (model.WavelengthShiftNm is { } shift && (shift.Value != 0.0 || shift.Fit))
            Add(Line(model.WavelengthShiftChoiceText() is { } at ? $"Wavelength shift at {at} (nm)" : "Wavelength shift (nm)", shift));
        if (model.DeltaOffsetEnabled) Add(Line("δΔ 1/λ (deg)", model.DeltaOffset1), Line("δΔ 1/λ² (deg)", model.DeltaOffset2));
        return options;
    }
}
