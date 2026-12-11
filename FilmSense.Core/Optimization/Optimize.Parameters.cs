#nullable disable
using System;
using System.Collections.Generic;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Optimization;

/// <summary>A model parameter as the optimizer sees it: the <see cref="Parameter"/>, its unique name (e.g.
/// "Amp.Osc0.Layer2"), the layer it belongs to (-1: a model-level parameter), and its key within the layer.</summary>
public sealed class FitParameter(Parameter p, string name, int layerIndex, string key)
{
    public Parameter Ref { get; } = p ?? throw new ArgumentNullException(nameof(p));
    public string Name { get; } = name;
    public int LayerIndex { get; } = layerIndex;
    public string ParamKey { get; } = key;

    /// <summary>The parameter's value; assigning clamps to [Min, Max] and does not notify the UI.</summary>
    public double Value
    {
        get => Ref.Value;
        set => Ref.SetValueSilently(Math.Max(Ref.Min, Math.Min(Ref.Max, value)));
    }

    public double Min { get => Ref.Min; set => Ref.Min = value; }
    public double Max { get => Ref.Max; set => Ref.Max = value; }
    public bool Fit { get => Ref.Fit; set => Ref.Fit = value; }
}

public partial class Optimize
{
    /// <summary>Receives one parameter of the walk: the parameter, its unique name, layer index, key, and whether it
    /// may be a fit variable (a disabled oscillator's parameters may not).</summary>
    private delegate void ParameterSink(Parameter p, string name, int layer, string key, bool fittable);

    /// <summary>
    /// Every parameter of <paramref name="m"/> in a fixed order — model-level options, then per layer the thickness,
    /// grading knobs and material parameters, then the backside films' thicknesses. Names and keys are part of saved
    /// projects, couplings and multi-sample designations; they must not change.
    /// <paramref name="activeGradeOnly"/>: only the knobs of a graded layer's active grade type (the others have no
    /// effect and would make the normal equations singular); otherwise all of them, so couplings can name any.
    /// </summary>
    private static void WalkParameters(ModelObject m, bool activeGradeOnly, ParameterSink sink)
    {
        // model-level parameters, each only while its feature is on (the angle offset and the wavelength shift always)
        void Global(Parameter p, string name) => sink(p, name, -1, name, true);
        if (m.IncludeBacksideReflection && m.BacksidePercent != null) Global(m.BacksidePercent, "BacksidePct");
        if (m.ThicknessNonUniformityEnabled && m.NonUniformityPercent != null) Global(m.NonUniformityPercent, "NonUniformityPct");
        if (m.AngleSpreadEnabled && m.AngleSpreadDeg != null) Global(m.AngleSpreadDeg, "AngleSpread");
        if (m.AngleOffsetDeg != null) Global(m.AngleOffsetDeg, "AngleOffset");
        if (m.DeltaOffsetEnabled)
        {
            if (m.DeltaOffset1 != null) Global(m.DeltaOffset1, "DeltaOffset1");
            if (m.DeltaOffset2 != null) Global(m.DeltaOffset2, "DeltaOffset2");
        }
        if (m.WavelengthShiftNm != null) Global(m.WavelengthShiftNm, "WavelengthShift");

        for (int l = 0; l < m.Layers.Count; l++)
        {
            int layer = l;
            void Own(Parameter p, string key) => sink(p, $"{key}.Layer{layer}", layer, key, true);

            Own(m.Layers[l].Thickness, "Thickness");

            var mat = m.Layers[l].Material;
            if (mat is GradedModel g)
            {
                bool standard = g.Type == GradeType.Standard;
                if (!activeGradeOnly || !standard) Own(g.Inhomogeneity, "Inhomog");
                if (!activeGradeOnly || standard)
                {
                    Own(g.TopPercent, "GradTop");
                    Own(g.BottomPercent, "GradBot");
                }
                if (g.ActiveShapeParam is { } shape) Own(shape, "GradShape");   // set only for the Standard type
                mat = g.Inner;
            }

            if (!WalkMaterial(mat, l, null, sink)) WalkLayerOnlyMaterial(mat, l, sink);
        }

        // backside films: thickness only; their index is Layers.Count + b, matching their position in the
        // optical-constant arrays (the Jacobian's layer cache then skips the whole front stack)
        for (int b = 0; b < m.BacksideLayers.Count; b++)
            sink(m.BacksideLayers[b].Thickness, $"Thickness.Backside{b}", m.Layers.Count + b, "Thickness", true);
    }

    /// <summary>Materials whose parameters can also sit inside another material (uniaxial arms "XY"/"Z", EMA
    /// constituents "M1"…): oscillator, Cauchy, FS Cauchy. Names are "{prefix}.{key}.Layer{l}" (no prefix at the
    /// top level). Returns false for any other material.</summary>
    private static bool WalkMaterial(IMaterialModel mat, int l, string prefix, ParameterSink sink)
    {
        string Key(string k) => prefix == null ? k : $"{prefix}.{k}";
        void Add(Parameter p, string k) => sink(p, $"{Key(k)}.Layer{l}", l, Key(k), true);

        switch (mat)
        {
            case OscillatorModel om:
                var bg = om.Params.Background;
                Add(bg.Einf, "Einf");
                Add(bg.UVAmp, "UVAmp");
                Add(bg.UVEn, "UVEn");
                Add(bg.IRAmp, "IRAmp");
                for (int o = 0; o < om.Params.Oscillators.Count; o++)
                    WalkOscillator(om.Params.Oscillators[o], o, l, prefix, sink);
                return true;
            case CauchyModel c:
                foreach (var (p, k) in new[] { (c.Params.A, "A"), (c.Params.B, "B"), (c.Params.C, "C"), (c.Params.kAmp, "kAmp"),
                                               (c.Params.Exp, "Exp"), (c.Params.Eg, "Eg"), (c.Params.D, "D") })
                    Add(p, k);
                return true;
            case CauchyFsModel f:
                foreach (var (p, k) in new[] { (f.Params.N633, "n633"), (f.Params.Nslope, "nSlope"), (f.Params.K633, "k633"),
                                               (f.Params.Kslope, "kSlope"), (f.Params.Cn, "Cn"), (f.Params.Dn, "Dn") })
                    Add(p, k);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Materials that only appear as a layer of their own: B-spline, uniaxial, and a user-built (not
    /// roughness) EMA film.</summary>
    private static void WalkLayerOnlyMaterial(IMaterialModel mat, int l, ParameterSink sink)
    {
        void Own(Parameter p, string key) => sink(p, $"{key}.Layer{l}", l, key, true);

        switch (mat)
        {
            case BSplineModel bs:
                Own(bs.Params.EpsInf, "EpsInf");
                for (int i = 0; i < bs.Params.Eps2Nodes.Count; i++) Own(bs.Params.Eps2Nodes[i], $"E2Node{i}");
                if (!bs.Params.KkConsistent)   // otherwise ε₁ follows from ε₂ by Kramers-Kronig
                    for (int i = 0; i < bs.Params.Eps1Nodes.Count; i++) Own(bs.Params.Eps1Nodes[i], $"E1Node{i}");
                break;
            case UniaxialModel uni:
                WalkMaterial(uni.MaterialXY, l, "XY", sink);
                if (uni.DifferenceMode)
                {
                    Own(uni.DiffA, "dA");
                    Own(uni.DiffB, "dB");
                    Own(uni.DiffC, "dC");
                }
                else
                {
                    WalkMaterial(uni.MaterialZ, l, "Z", sink);
                }
                if (uni.Biaxial)
                {
                    if (uni.DifferenceMode)
                    {
                        Own(uni.DiffYA, "dAy");
                        Own(uni.DiffYB, "dBy");
                        Own(uni.DiffYC, "dCy");
                    }
                    else if (uni.MaterialY != null)
                    {
                        WalkMaterial(uni.MaterialY, l, "Y", sink);
                    }
                }
                // the orientation (Psi turns the material about its own z′ axis: nothing to fit when uniaxial)
                Own(uni.Phi, "Phi");
                Own(uni.Theta, "Theta");
                if (uni.Biaxial) Own(uni.Psi, "Psi");
                break;
            case EMAModel ema when !ema.IsRoughness:
                var parts = ema.Params.Constituents;
                // "% material 2" is the mixing knob (material 1's share follows); constituents fit as M1., M2., …
                if (parts.Count >= 2 && parts[1].Fraction != null) Own(parts[1].Fraction, "Frac2");
                if (ema.Params.Depol != null) Own(ema.Params.Depol, "Depol");
                for (int c = 0; c < parts.Count; c++)
                    if (parts[c].Material is { } inner) WalkMaterial(inner, l, $"M{c + 1}", sink);
                break;
        }
    }

    /// <summary>One oscillator's parameters, named "{prefix.}{p}.Osc{o}.Layer{l}" with key "{prefix.}Osc{o}.{p}". A
    /// disabled oscillator's parameters stay addressable but never fit. Any oscillator type without a case here still
    /// contributes its tagged parameters under their own names, so a new type can't silently become unfittable.</summary>
    private static void WalkOscillator(OscillatorBase osc, int o, int l, string prefix, ParameterSink sink)
    {
        string pre = prefix == null ? "" : prefix + ".";
        void Add(Parameter p, string name) => sink(p, $"{pre}{name}.Osc{o}.Layer{l}", l, $"{pre}Osc{o}.{name}", osc.Enabled);

        switch (osc)
        {
            case TaucLorentzOscillator t:
                Add(t.Amp, "Amp"); Add(t.Br, "Br"); Add(t.En, "En"); Add(t.Eg, "Eg");
                break;
            case GaussianOscillator g:
                Add(g.Amp, "Amp"); Add(g.Br, "Br"); Add(g.En, "En");
                break;
            case CodyLorentzOscillator c:
                Add(c.Amp, "Amp"); Add(c.Br, "Br"); Add(c.En, "En"); Add(c.Eg, "Eg");
                Add(c.Ep, "Ep"); Add(c.Et, "Et"); Add(c.Eu, "Eu");
                break;
            case LorentzOscillator lo:
                Add(lo.Amp, "Amp"); Add(lo.Br, "Br"); Add(lo.En, "En");
                break;
            case DrudeOscillator d:
                Add(d.Ep, "Ep"); Add(d.Br, "Br");
                break;
            default:
                foreach (var p in osc.Parameters) Add(p, p.Name);
                break;
        }
    }

    /// <summary>Every parameter of the model by unique name (all grading knobs included).</summary>
    public static Dictionary<string, FitParameter> CollectAllParamsForModel(ModelObject m)
    {
        var all = new Dictionary<string, FitParameter>(StringComparer.Ordinal);
        WalkParameters(m, activeGradeOnly: false, (p, name, layer, key, _) => all[name] = new FitParameter(p, name, layer, key));
        return all;
    }

    /// <summary>This instance's parameter map and fit list. A fit variable is a fittable parameter whose Fit flag is
    /// set and which is not coupled (a coupled parameter follows its master in the forward model).</summary>
    private void CollectParameters()
    {
        fitParams = new List<FitParameter>();
        allParams = new Dictionary<string, FitParameter>();
        if (forwardOnly) return;

        WalkParameters(model, activeGradeOnly: true, (p, name, layer, key, fittable) =>
        {
            var fp = new FitParameter(p, name, layer, key);
            allParams[name] = fp;
            if (fittable && fp.Fit && string.IsNullOrEmpty(p.CoupledTo)) fitParams.Add(fp);
        });
    }
}
