#nullable disable
using System;
using System.Collections.Generic;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.Analysis;

/// <summary>Helpers to create default layers/materials and to enumerate a material's editable parameters.</summary>
public static class LayerFactory
{
    /// <summary>The built-in material kinds; "from File" loads any supported material file.</summary>
    public const string FromFileKind = "from File";

    /// <summary>Material kinds offered when adding/replacing a layer. B-Spline / Void are
    /// still supported types (loaded models, extraction, "from File") but are kept off this menu.</summary>
    public static readonly string[] MaterialKinds = { "Cauchy", "Cauchy FS", "Oscillator", FromFileKind };

    private static readonly string[] FilmColors =
    {
        "#4FC3F7", "#BA68C8", "#4DD0A1", "#FFB74D", "#F06292", "#9CCC65", "#FF8A65", "#7986CB", "#A1887F", "#4DB6AC",
    };

    private const string SubstrateColor = "#5C6370";

    public static IMaterialModel CreateMaterial(string kind)
    {
        return kind switch
        {
            "Oscillator" => new OscillatorModel(new OscillatorParameters()),
            "EMA" => CreateEmaFilm(),
            "Cauchy FS" => new CauchyFsModel(new CauchyFsParameters()),
            "B-Spline" => BSplineModel.CreateDefault(),
            "Void" => new VoidModel(),
            _ => new CauchyModel(new CauchyParameters()),
        };
    }

    /// <summary>
    /// A user-built effective-medium film: Bruggeman by default (depolarization 1/3), two blank
    /// constituents, and "% material 2" as the fit parameter. Constituents accept ANY material
    /// kind - the EMA is a wrapper around the standard material calculation.
    /// </summary>
    public static EMAModel CreateEmaFilm()
    {
        var p = new EMAParameters
        {
            Depolarization = 1.0 / 3.0,
            // Editable + fittable, but NOT fit by default (like the mix fraction).
            Depol = new Parameter("Depol", 1.0 / 3.0, false, 0.0, 1.0, 0),
        };
        p.Constituents.Add(new EMAConstituent
        {
            Material = null,
            Fraction = new Parameter("%Mat1", 50, false, 0, 100, 0, "%"),
        });
        p.Constituents.Add(new EMAConstituent
        {
            Material = null,
            Fraction = new Parameter("%Mat2", 50, false, 0, 100, 0, "%"),
        });
        return new EMAModel(p) { Method = EMAMethod.Bruggeman };
    }

    /// <summary>The lowest thickness an interfacial layer may take by default: like the roughness layer's, it may go
    /// below zero (owner, 2026-12-09).</summary>
    public const double InterfacialMinThickness = -10.0;

    /// <summary>
    /// An interfacial layer, as the FS-1's INTERFACIAL layer type: a Bruggeman mix (depolarization 1/3) of the layers
    /// directly below and above it, <paramref name="mixPercent"/> ("%Mix") being the share of the layer above. Its
    /// constituents are bound to the neighbors once it is in a stack (<see cref="ModelObject.AnchorInterfacialToNeighbors"/>).
    /// </summary>
    public static EMAModel CreateInterfacial(double mixPercent = 50)
    {
        var p = new EMAParameters
        {
            Depolarization = 1.0 / 3.0,
            Depol = new Parameter("Depol", 1.0 / 3.0, false, 0.0, 1.0, 0),
        };
        p.Constituents.Add(new EMAConstituent { IsVoid = true, Fraction = new Parameter("%Mat1", 100 - mixPercent, false, 0, 100, 0, "%") });
        p.Constituents.Add(new EMAConstituent { IsVoid = true, Fraction = new Parameter("%Mix", mixPercent, false, 0, 100, 0, "%") });
        return new EMAModel(p) { Method = EMAMethod.Bruggeman, IsInterfacialLayer = true };
    }

    /// <summary>An interfacial layer's thickness may go down to <see cref="InterfacialMinThickness"/>: applied when the
    /// layer is created and when a layer takes the interfacial material. A lower limit already set is kept.</summary>
    public static void ApplyInterfacialThicknessLimit(LayerModel layer)
    {
        if (layer is { IsSubstrate: false, Thickness: { } t } && ModelObject.Interfacial(layer.Material) != null && t.Min > InterfacialMinThickness)
            t.Min = InterfacialMinThickness;
    }

    /// <summary>
    /// The layer NAME is simply the material / file label ("Cauchy", "Ta2O5", "Si"); the stack
    /// position and kind ("Layer 1: Cauchy" / "Substrate: Si") render as the row's subtitle,
    /// computed live from the stack — names never carry position.
    /// </summary>
    /// <summary>The stack color a layer gets by default: the substrate gray, else the film palette by layer number.</summary>
    public static string DefaultColor(LayerModel layer)
        => layer.IsSubstrate ? SubstrateColor : FilmColors[Math.Max(0, layer.Index - 1) % FilmColors.Length];

    public static string FormatName(bool isSubstrate, string materialLabel)
        => string.IsNullOrWhiteSpace(materialLabel) ? (isSubstrate ? "Substrate" : "Layer") : materialLabel;

    public static LayerModel CreateSubstrate(IMaterialModel material, string label)
    {
        var thickness = new Parameter("Thickness", 1_000_000, false, 0, 1e9);
        return new LayerModel(FormatName(true, label), 0, material, thickness, SubstrateColor, isSubstrate: true);
    }

    public static LayerModel CreateFilm(IMaterialModel material, int colorIndex, string label, double thicknessNm = 0.0)
    {
        var thickness = new Parameter("Thickness", thicknessNm, true, 0, 100000, 0, "nm");
        string color = FilmColors[((colorIndex % FilmColors.Length) + FilmColors.Length) % FilmColors.Length];
        var layer = new LayerModel(FormatName(false, label), 1, material, thickness, color, isSubstrate: false);
        ApplyInterfacialThicknessLimit(layer);
        return layer;
    }

    /// <summary>
    /// Re-assigns logical indices (substrate 0, films above it counting up) and
    /// re-bonds any EMA roughness layer to the layer directly below it (the roughness coupling must
    /// follow the stack on every structural change - see <see cref="ModelObject.AnchorRoughnessToLayerBelow"/>).
    /// </summary>
    public static void RecalculateLayerIndices(ModelObject model)
    {
        if (model?.Layers == null) return;
        int substrateListIdx = model.Layers.FindIndex(l => l.IsSubstrate);
        if (substrateListIdx >= 0)
            for (int i = 0; i < model.Layers.Count; i++)
                model.Layers[i].Index = i - substrateListIdx;

        // Keep the roughness EMA bonded to the layer beneath it after any add/remove/reorder.
        model.AnchorRoughnessToLayerBelow();
    }

    /// <summary>The layer number shown to the user, as on the FS-1: the substrate 0, the films on it 1, 2, … upward,
    /// the backside films −1, −2, … outward. <paramref name="combined"/> is the combined index (front stack from the
    /// substrate up, then the backside films).</summary>
    public static int DisplayNumber(ModelObject m, int combined)
    {
        int front = m.Layers.Count;
        if (combined >= front) return -(combined - front + 1);
        return combined - Math.Max(0, m.Layers.FindIndex(l => l.IsSubstrate));
    }

    /// <summary>"Layer -1: AR coat", "Layer 0: Si" (the substrate), "Layer 2: SiO2" (see <see cref="DisplayNumber"/>).
    /// Lists of layers are ordered by that number.</summary>
    public static string DisplayLabel(ModelObject m, int combined)
    {
        int front = m.Layers.Count;
        var layer = combined < front ? m.Layers[combined] : m.BacksideLayers[combined - front];
        return $"Layer {DisplayNumber(m, combined)}: {layer.Name}";
    }

    /// <summary>Adds a top 50/50 EMA roughness layer (coupled to the underlying film). Returns false if not possible.</summary>
    public static bool AddRoughness(ModelObject model, double thicknessNm = 0.0)
    {
        if (model.Layers.Count < 1) return false; // need at least a substrate to roughen

        int existing = model.Layers.FindIndex(l => l.Material is EMAModel { IsRoughness: true });
        if (existing >= 0)
        {
            model.RoughnessEnabled = true;
            return true;
        }

        // Roughness couples to the current topmost layer. That is normally the top film, but it may also
        // be the SUBSTRATE itself (substrate-surface roughness, e.g. a rough Si wafer, is a valid model).
        int underlyingListIdx = model.Layers.Count - 1;

        var emaParams = new EMAParameters { Depolarization = 1.0 / 3.0 };
        emaParams.Constituents.Add(new EMAConstituent
        {
            Fraction = new Parameter("f", 0.5, false, 0.0, 1.0),
            CoupledLayerIndex = underlyingListIdx,
            IsVoid = false,
        });
        emaParams.Constituents.Add(new EMAConstituent
        {
            Fraction = new Parameter("f", 0.5, false, 0.0, 1.0),
            IsVoid = true,
        });

        var ema = new EMAModel(emaParams) { Method = EMAMethod.Bruggeman, IsRoughnessLayer = true };
        var rough = new LayerModel("Roughness (EMA 50/50)", 0, ema,
            new Parameter("Thickness", thicknessNm, true, -10.0, 20.0, 0, "nm"), "#6A6A6A", isSubstrate: false);

        model.Layers.Add(rough);
        model.RoughnessEnabled = true;
        RecalculateLayerIndices(model);
        return true;
    }

    /// <summary>Removes the top EMA roughness layer if present.</summary>
    public static void RemoveRoughness(ModelObject model)
    {
        var rough = model.Layers.Find(l => l.Material is EMAModel { IsRoughness: true });
        if (rough != null) model.Layers.Remove(rough);
        model.RoughnessEnabled = false;
        RecalculateLayerIndices(model);
    }

    /// <summary>
    /// Returns the editable parameters with display labels. For anisotropic layers, the XY (ordinary)
    /// and Z (extraordinary) sub-material parameters are returned with "XY"/"Z" prefixes (a biaxial layer's with
    /// "X"/"Y"/"Z"), then the orientation angles.
    /// </summary>
    public static IReadOnlyList<(Parameter Param, string Label)> GetEditableParameterRows(IMaterialModel material)
    {
        var rows = new List<(Parameter, string)>();
        if (material is UniaxialModel u)
        {
            string first = u.Biaxial ? "X" : "XY";   // a uniaxial material's ordinary index serves both x′ and y′
            foreach (var p in GetEditableParameters(u.MaterialXY)) rows.Add((p, $"{first} {p.Name}"));
            if (u.DifferenceMode)
            {
                if (u.Biaxial)
                {
                    rows.Add((u.DiffYA, "dAy"));
                    rows.Add((u.DiffYB, "dBy"));
                    rows.Add((u.DiffYC, "dCy"));
                }

                rows.Add((u.DiffA, "dA"));
                rows.Add((u.DiffB, "dB"));
                rows.Add((u.DiffC, "dC"));
            }
            else
            {
                if (u.Biaxial && u.MaterialY != null)
                    foreach (var p in GetEditableParameters(u.MaterialY)) rows.Add((p, $"Y {p.Name}"));
                foreach (var p in GetEditableParameters(u.MaterialZ)) rows.Add((p, $"Z {p.Name}"));
            }

            rows.Add((u.Phi, "Phi"));
            rows.Add((u.Theta, "Theta"));
            if (u.Biaxial) rows.Add((u.Psi, "Psi"));   // turns the material about its own z′ axis: nothing to see when uniaxial
        }
        else if (material is GradedModel g)
        {
            foreach (var p in GetEditableParameters(g.Inner)) rows.Add((p, p.Name));
            if (g.Type == GradeType.Standard)
            {
                rows.Add((g.TopPercent, "Top %"));
                rows.Add((g.BottomPercent, "Bottom %"));
                if (g.ActiveShapeParam is { } shape)
                    rows.Add((shape, shape.Name));
            }
            else
            {
                rows.Add((g.Inhomogeneity, "%Inhomog"));
            }

            rows.Add((g.Slices, "Slices"));
        }
        else if (material is BSplineModel bs)
        {
            // Label each node with its photon energy (eV) so the user can pick which node to fit,
            // marching from the transparent edge toward the UV. Nodes are ascending in energy.
            rows.Add((bs.Params.EpsInf, "EpsInf"));
            var en = bs.Params.NodeEnergies;
            for (int i = 0; i < bs.Params.Eps2Nodes.Count; i++)
            {
                double ev = en != null && i < en.Length ? en[i] : 0.0;
                rows.Add((bs.Params.Eps2Nodes[i], $"eps2 {ev:F2} eV"));
            }

            if (!bs.Params.KkConsistent)
                for (int i = 0; i < bs.Params.Eps1Nodes.Count; i++)
                {
                    double ev = en != null && i < en.Length ? en[i] : 0.0;
                    rows.Add((bs.Params.Eps1Nodes[i], $"eps1 {ev:F2} eV"));
                }
        }
        else if (material is EMAModel { IsInterfacialLayer: true } mix)
        {
            // The FS-1's one parameter: the neighbors are the constituents, and the depolarization stays 1/3.
            if (mix.Params.Constituents.Count >= 2 && mix.Params.Constituents[1].Fraction != null)
                rows.Add((mix.Params.Constituents[1].Fraction, "%Mix"));
        }
        else if (material is EMAModel ema && !ema.IsRoughness)
        {
            if (ema.Params.Constituents.Count >= 2 && ema.Params.Constituents[1].Fraction != null)
                rows.Add((ema.Params.Constituents[1].Fraction, "%Mat2"));
            if (ema.Params.Depol != null)
                rows.Add((ema.Params.Depol, "Depol"));
            for (int i = 0; i < ema.Params.Constituents.Count; i++)
                if (ema.Params.Constituents[i].Material is { } cm)
                    foreach (var p in GetEditableParameters(cm))
                        rows.Add((p, $"M{i + 1} {p.Name}"));
        }
        else
        {
            foreach (var p in GetEditableParameters(material)) rows.Add((p, p.Name));
        }

        return rows;
    }

    /// <summary>Turns off every editable parameter's Fit flag — saved and opened layer files act
    /// as fixed references until the user deliberately re-enables fitting.</summary>
    public static void DisableFits(IMaterialModel material)
    {
        foreach (var p in GetEditableParameters(material))
            p.Fit = false;
    }

    /// <summary>Returns the editable scalar parameters for a material (for inline editing).</summary>
    public static IReadOnlyList<Parameter> GetEditableParameters(IMaterialModel material)
    {
        var list = new List<Parameter>();
        switch (material)
        {
            case CauchyModel c:
                list.Add(c.Params.A);
                list.Add(c.Params.B);
                list.Add(c.Params.C);
                list.Add(c.Params.kAmp);
                list.Add(c.Params.Exp);
                list.Add(c.Params.Eg);
                if (c.Params.UsesD) list.Insert(3, c.Params.D);   // A B C D, then the Urbach tail
                break;
            case CauchyFsModel cfs:
                list.Add(cfs.Params.N633);
                list.Add(cfs.Params.Nslope);
                if (cfs.Params.UsesCauchyXTerms)   // n633 nSlope Cn Dn, then the Urbach tail
                {
                    list.Add(cfs.Params.Cn);
                    list.Add(cfs.Params.Dn);
                }
                list.Add(cfs.Params.K633);
                list.Add(cfs.Params.Kslope);
                break;
            case OscillatorModel g:
                foreach (var p in g.Params.Parameters) list.Add(p);
                break;
            case BSplineModel bs:
                list.Add(bs.Params.EpsInf);
                foreach (var p in bs.Params.Eps2Nodes) list.Add(p);
                if (!bs.Params.KkConsistent)
                    foreach (var p in bs.Params.Eps1Nodes) list.Add(p);
                break;
            case UniaxialModel u:
                // every arm and knob, the ones not in use too (as for a graded layer below), so DisableFits covers them
                list.AddRange(GetEditableParameters(u.MaterialXY));
                list.AddRange(GetEditableParameters(u.MaterialY));
                list.AddRange(GetEditableParameters(u.MaterialZ));
                list.Add(u.DiffA);
                list.Add(u.DiffB);
                list.Add(u.DiffC);
                list.Add(u.DiffYA);
                list.Add(u.DiffYB);
                list.Add(u.DiffYC);
                list.Add(u.Phi);
                list.Add(u.Theta);
                list.Add(u.Psi);
                break;
            case GradedModel g:
                // BOTH grade types' knobs, so DisableFits and coupling sweeps cover the
                // inactive set too (only the active type's params are shown/fit).
                list.AddRange(GetEditableParameters(g.Inner));
                list.Add(g.Inhomogeneity);
                list.Add(g.TopPercent);
                list.Add(g.BottomPercent);
                list.Add(g.ShapeRate);
                list.Add(g.ShapePower);
                list.Add(g.ShapeSteepness);
                list.Add(g.Slices);
                break;
            case EMAModel { IsInterfacialLayer: true } mix:
                if (mix.Params.Constituents.Count >= 2 && mix.Params.Constituents[1].Fraction != null)
                    list.Add(mix.Params.Constituents[1].Fraction);
                break;
            case EMAModel ema when !ema.IsRoughness:
                if (ema.Params.Constituents.Count >= 2 && ema.Params.Constituents[1].Fraction != null)
                    list.Add(ema.Params.Constituents[1].Fraction);
                if (ema.Params.Depol != null)
                    list.Add(ema.Params.Depol);
                foreach (var c in ema.Params.Constituents)
                    if (c.Material != null)
                        list.AddRange(GetEditableParameters(c.Material));
                break;
        }

        return list;
    }
}
