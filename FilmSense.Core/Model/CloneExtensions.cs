#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Model;

/// <summary>
/// Deep copy of the model graph by runtime type: parameters, oscillators, materials (nested ones included), layers
/// and whole models. A type without a case here throws, so a new material can't be copied half-way unnoticed.
/// </summary>
public static class CloneExtensions
{
    public static T DeepClone<T>(this T obj) where T : class =>
        obj == null ? null : (T)Copy(obj);

    private static object Copy(object obj) => obj switch
    {
        Parameter p => CopyParameter(p),
        UniversalBackground bg => bg.DeepClone<UniversalBackground>(),
        OscillatorBase osc when IsKnownOscillator(osc) => CopyOscillator(osc),
        OscillatorModel om => new OscillatorModel(CopyOscillatorParameters(om.Params)),
        TabulatedModel tab => new TabulatedModel(CopyTable(tab.Params)),
        VoidModel => new VoidModel(),
        EMAModel ema => CopyEma(ema),
        CauchyModel cm => new CauchyModel(CopyCauchy(cm.Params)),
        CauchyFsModel fs => new CauchyFsModel(CopyCauchyFs(fs.Params)),
        BSplineModel bs => new BSplineModel(CopyBSpline(bs.Params)),
        LayerModel layer => CopyLayer(layer),
        UniaxialModel uni => CopyUniaxial(uni),
        GradedModel gr => CopyGraded(gr),
        CoupledModel cp => new CoupledModel
        {
            TargetLayerIndex = cp.TargetLayerIndex,
            TargetSampleIndex = cp.TargetSampleIndex,
            TargetModel = cp.TargetModel,   // a runtime link, re-bound by Optimize.BindCrossSampleLayerCouplings
        },
        ModelObject model => CopyModel(model),
        _ => throw new NotSupportedException($"DeepClone not implemented for type {obj.GetType().FullName}"),
    };

    private static Parameter CopyParameter(Parameter p) => new(p.Name, p.Value, p.Fit, p.Min, p.Max, p.Increment, p.Unit)
    {
        IsMSA = p.IsMSA,
        CoupledTo = p.CoupledTo,
        CouplingExpression = p.CouplingExpression,
        Adjustment = p.Adjustment,
    };

    private static bool IsKnownOscillator(OscillatorBase o) =>
        o is GaussianOscillator or TaucLorentzOscillator or LorentzOscillator or DrudeOscillator or CodyLorentzOscillator;

    // the tagged parameters (fresh copies) plus the enabled state
    private static OscillatorBase CopyOscillator(OscillatorBase osc)
    {
        OscillatorBase copy = osc switch
        {
            GaussianOscillator g => g.DeepClone<GaussianOscillator>(),
            TaucLorentzOscillator t => t.DeepClone<TaucLorentzOscillator>(),
            LorentzOscillator l => l.DeepClone<LorentzOscillator>(),
            DrudeOscillator d => d.DeepClone<DrudeOscillator>(),
            _ => ((CodyLorentzOscillator)osc).DeepClone<CodyLorentzOscillator>(),
        };
        copy.Enabled = osc.Enabled;
        return copy;
    }

    private static OscillatorParameters CopyOscillatorParameters(OscillatorParameters p) =>
        new(p.Background.DeepClone<UniversalBackground>(),
            new List<OscillatorBase>(p.Oscillators.Select(o => o.DeepClone<OscillatorBase>())));

    private static TabulatedParameters CopyTable(TabulatedParameters p) => new()
    {
        Wavelengths = p.Wavelengths == null ? null : new List<double>(p.Wavelengths),
        N = p.N == null ? null : new List<double>(p.N),
        K = p.K == null ? null : new List<double>(p.K),
        Units = p.Units,
    };

    private static EMAModel CopyEma(EMAModel ema)
    {
        var p = new EMAParameters
        {
            Depolarization = ema.Params.Depolarization,
            Depol = ema.Params.Depol?.DeepClone<Parameter>(),
        };
        p.Constituents.Clear();
        p.Constituents.AddRange(ema.Params.Constituents.Select(c => new EMAConstituent
        {
            Fraction = c.Fraction.DeepClone<Parameter>(),
            IsVoid = c.IsVoid,
            CoupledLayerIndex = c.CoupledLayerIndex,
            Material = c.Material?.DeepClone<IMaterialModel>(),
            DisplayLabel = c.DisplayLabel,
        }));
        return new EMAModel(p) { Method = ema.Method, IsRoughnessLayer = ema.IsRoughnessLayer, IsInterfacialLayer = ema.IsInterfacialLayer };
    }

    private static CauchyParameters CopyCauchy(CauchyParameters p) => new()
    {
        A = p.A.DeepClone<Parameter>(),
        B = p.B.DeepClone<Parameter>(),
        C = p.C.DeepClone<Parameter>(),
        kAmp = p.kAmp.DeepClone<Parameter>(),
        Exp = p.Exp.DeepClone<Parameter>(),
        Eg = p.Eg.DeepClone<Parameter>(),
        D = p.D.DeepClone<Parameter>(),
        CauchyX = p.CauchyX,
    };

    private static CauchyFsParameters CopyCauchyFs(CauchyFsParameters p) => new()
    {
        N633 = p.N633.DeepClone<Parameter>(),
        Nslope = p.Nslope.DeepClone<Parameter>(),
        K633 = p.K633.DeepClone<Parameter>(),
        Kslope = p.Kslope.DeepClone<Parameter>(),
        Cn = p.Cn.DeepClone<Parameter>(),
        Dn = p.Dn.DeepClone<Parameter>(),
        CauchyX = p.CauchyX,
    };

    private static BSplineParameters CopyBSpline(BSplineParameters p) => new()
    {
        NodeEnergies = p.NodeEnergies != null ? (double[])p.NodeEnergies.Clone() : Array.Empty<double>(),
        Eps2Nodes = new List<Parameter>(p.Eps2Nodes.Select(x => x.DeepClone<Parameter>())),
        Eps1Nodes = new List<Parameter>(p.Eps1Nodes.Select(x => x.DeepClone<Parameter>())),
        EpsInf = p.EpsInf.DeepClone<Parameter>(),
        NodeSpacingEv = p.NodeSpacingEv,
        KkConsistent = p.KkConsistent,
    };

    private static LayerModel CopyLayer(LayerModel source)
    {
        var copy = new LayerModel { Material = source.Material?.DeepClone<IMaterialModel>() };
        copy.Thickness = source.Thickness.DeepClone<Parameter>();
        (copy.Name, copy.Index, copy.LayerColor) = (source.Name, source.Index, source.LayerColor);
        (copy.IsSubstrate, copy.MissingMaterial) = (source.IsSubstrate, source.MissingMaterial);
        return copy;
    }

    private static UniaxialModel CopyUniaxial(UniaxialModel u) =>
        new(u.MaterialXY?.DeepClone<IMaterialModel>(), u.MaterialZ?.DeepClone<IMaterialModel>())
        {
            DifferenceMode = u.DifferenceMode,
            DiffA = u.DiffA.DeepClone<Parameter>(),
            DiffB = u.DiffB.DeepClone<Parameter>(),
            DiffC = u.DiffC.DeepClone<Parameter>(),
            Biaxial = u.Biaxial,
            MaterialY = u.MaterialY?.DeepClone<IMaterialModel>(),
            DiffYA = u.DiffYA.DeepClone<Parameter>(),
            DiffYB = u.DiffYB.DeepClone<Parameter>(),
            DiffYC = u.DiffYC.DeepClone<Parameter>(),
            Phi = u.Phi.DeepClone<Parameter>(),
            Theta = u.Theta.DeepClone<Parameter>(),
            Psi = u.Psi.DeepClone<Parameter>(),
        };

    private static GradedModel CopyGraded(GradedModel g) => new(g.Inner?.DeepClone<IMaterialModel>())
    {
        Type = g.Type,
        Profile = g.Profile,
        Inhomogeneity = g.Inhomogeneity.DeepClone<Parameter>(),
        TopPercent = g.TopPercent.DeepClone<Parameter>(),
        BottomPercent = g.BottomPercent.DeepClone<Parameter>(),
        ShapeRate = g.ShapeRate.DeepClone<Parameter>(),
        ShapePower = g.ShapePower.DeepClone<Parameter>(),
        ShapeSteepness = g.ShapeSteepness.DeepClone<Parameter>(),
        Slices = g.Slices.DeepClone<Parameter>(),
    };

    private static ModelObject CopyModel(ModelObject m)
    {
        var copy = new ModelObject
        {
            RoughnessEnabled = m.RoughnessEnabled,
            LedCorrectionEnabled = m.LedCorrectionEnabled,
            IncludeBacksideReflection = m.IncludeBacksideReflection,
            TransmissionEllipsometry = m.TransmissionEllipsometry,
            RoughnessStealingEnabled = m.RoughnessStealingEnabled,
            BacksidePercent = m.BacksidePercent?.DeepClone(),
            ThicknessNonUniformityEnabled = m.ThicknessNonUniformityEnabled,
            NonUniformityPercent = m.NonUniformityPercent?.DeepClone(),
            AngleOffsetDeg = m.AngleOffsetDeg?.DeepClone(),
            AngleSpreadEnabled = m.AngleSpreadEnabled,
            AngleSpreadDeg = m.AngleSpreadDeg?.DeepClone(),
            DeltaOffsetEnabled = m.DeltaOffsetEnabled,
            DeltaOffset1 = m.DeltaOffset1?.DeepClone(),
            DeltaOffset2 = m.DeltaOffset2?.DeepClone(),
            WavelengthShiftNm = m.WavelengthShiftNm?.DeepClone(),
            WavelengthShiftWavelengths = new List<double>(m.WavelengthShiftWavelengths ?? new List<double>()),
            IncludeDepolarization = m.IncludeDepolarization,
            IntensityFitEnabled = m.IntensityFitEnabled,
            MuellerModeling = m.MuellerModeling,
            Element = m.Element?.Clone(),
        };
        copy.Layers.AddRange(m.Layers.Select(l => l.DeepClone<LayerModel>()));
        copy.BacksideLayers.AddRange(m.BacksideLayers.Select(l => l.DeepClone<LayerModel>()));
        return copy;
    }
}
