#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>The optical model: an ordered layer stack plus model-level flags.</summary>
[Serializable]
public class ModelObject
{
    public List<LayerModel> Layers { get; set; }

    [JsonProperty]
    public bool RoughnessEnabled { get; set; } = false;

    [JsonProperty]
    public bool LedCorrectionEnabled { get; set; } = true;

    /// <summary>
    /// When enabled, the forward model adds incoherent reflections from the (bare) back surface of
    /// the substrate. The substrate layer's Thickness is used for the absorption attenuation; for a
    /// transparent substrate the thickness has no effect.
    /// </summary>
    [JsonProperty]
    public bool IncludeBacksideReflection { get; set; } = false;

    /// <summary>
    /// Transmission ellipsometry data (an option of backside reflection): the ellipsometric data is modeled as the beam
    /// that has passed through the sample (front films, substrate, backside films), tan(Psi)·e^(i·Delta) = tp/ts, with
    /// the internal substrate reflections added like the backside beams in reflection (scaled by
    /// <see cref="BacksidePercent"/>). Takes effect only while backside reflection is on; see
    /// <see cref="IsTransmissionEllipsometry"/>.
    /// </summary>
    [JsonProperty]
    public bool TransmissionEllipsometry { get; set; } = false;

    /// <summary>True when the ellipsometric data is modeled in transmission (backside reflection on, with
    /// <see cref="TransmissionEllipsometry"/>).</summary>
    [JsonIgnore]
    public bool IsTransmissionEllipsometry => IncludeBacksideReflection && TransmissionEllipsometry;

    /// <summary>
    /// Roughness thickness approach for THIS model (serialized with models/projects, so a saved
    /// analysis always recomputes exactly as it was saved): true = Stealing (the slab below the
    /// roughness contributes thickness − roughness/2; the reported film thickness includes half
    /// the roughness), false = Standard (roughness simply adds on top). Null = legacy file —
    /// the global AnalysisSettings fallback applies, preserving pre-flag behavior.
    /// </summary>
    public bool? RoughnessStealingEnabled { get; set; }

    /// <summary>
    /// Fraction (percent, 0-100) of the backside-reflected light collected by the detector.
    /// 100% = all backside beams reach the detector; 0% = front-surface only. Fittable.
    /// </summary>
    [JsonProperty]
    public Parameter BacksidePercent { get; set; } = new Parameter("Backside %", 100, false, 0, 100, 0, "%");

    /// <summary>
    /// When enabled, the forward model averages incoherently over a Gaussian distribution of film
    /// thicknesses (9-point convolution) to model thickness non-uniformity across the measurement
    /// spot. All film thicknesses scale together; the substrate is unaffected.
    /// </summary>
    [JsonProperty]
    public bool ThicknessNonUniformityEnabled { get; set; } = false;

    /// <summary>
    /// Thickness non-uniformity (percent): the FWHM of the Gaussian thickness distribution as a
    /// percentage of the nominal thickness. Fittable while non-uniformity is enabled.
    /// </summary>
    [JsonProperty]
    public Parameter NonUniformityPercent { get; set; } = new Parameter("%Nonuniform", 3.0, false, 0.0, 50.0, 0, "%");

    /// <summary>
    /// A common offset (degrees) added to EVERY measured angle of incidence in the forward model, to
    /// correct a small systematic chamber/stage angle error shared across all angles. Default 0 (no
    /// effect). Fittable: enable its Fit flag to let the fit solve the offset for multi-angle data.
    /// </summary>
    [JsonProperty]
    public Parameter AngleOffsetDeg { get; set; } = new Parameter("Angle offset", 0.0, false, -10.0, 10.0, 0, "deg");

    /// <summary>
    /// When enabled, the forward model averages incoherently over a Gaussian distribution of
    /// angles of incidence (9-point convolution) to model the angular spread of the probe beam
    /// (beam divergence / focusing optics). Applies on top of the common angle offset.
    /// </summary>
    [JsonProperty]
    public bool AngleSpreadEnabled { get; set; } = false;

    /// <summary>
    /// Angle spread (degrees): the FWHM of the Gaussian angle-of-incidence distribution.
    /// Fittable while angle spread is enabled.
    /// </summary>
    [JsonProperty]
    public Parameter AngleSpreadDeg { get; set; } = new Parameter("Angle spread", 1.0, false, 0.0, 10.0, 0, "deg");

    /// <summary>
    /// When enabled, a wavelength-dependent offset is added to the model Delta (degrees) to correct a
    /// systematic retardance error (e.g. window/cell birefringence). The offset only rotates C and S
    /// (Delta); N (=cos 2Psi) is unaffected. Two fittable coefficients give the shape
    /// δΔ(λ) = A·(λref/λ) + B·(λref/λ)² with λref = 500 nm (so A, B are the 1/λ and 1/λ² contributions
    /// in degrees at 500 nm). See <see cref="DeltaOffset1"/> / <see cref="DeltaOffset2"/>.
    /// </summary>
    [JsonProperty]
    public bool DeltaOffsetEnabled { get; set; } = false;

    /// <summary>First delta-offset coefficient A (degrees): the δΔ = A·(λref/λ) term. Fittable while
    /// <see cref="DeltaOffsetEnabled"/> is on.</summary>
    [JsonProperty]
    public Parameter DeltaOffset1 { get; set; } = new Parameter("δΔ (1/λ)", 0.0, false, -45.0, 45.0, 0, "deg");

    /// <summary>Second delta-offset coefficient B (degrees): the δΔ = B·(λref/λ)² term. Fittable while
    /// <see cref="DeltaOffsetEnabled"/> is on.</summary>
    [JsonProperty]
    public Parameter DeltaOffset2 { get; set; } = new Parameter("δΔ (1/λ²)", 0.0, false, -45.0, 45.0, 0, "deg");

    /// <summary>Reference wavelength (nm) for the delta-offset series, so its coefficients stay O(degrees).</summary>
    public const double DeltaOffsetRefNm = 500.0;

    /// <summary>
    /// A wavelength shift (nm) for a source whose wavelength is not the one its data carry: at the data wavelengths it
    /// applies to (<see cref="WavelengthShiftAppliesTo"/>) the ellipsometric model is computed at wavelength + shift
    /// wherever the wavelength enters (the layers' optical constants, the phase thickness, the backside path, the Delta
    /// offset, and an LED's whole band with the LED bandwidth correction): Optimize.ModelWavelengths. Default 0 (no
    /// effect). Fittable. Reflectance and transmittance data are computed without it; the smooth model curve between the
    /// data wavelengths has it when every data wavelength does (<see cref="WavelengthShiftIsForAll"/>).
    /// </summary>
    [JsonProperty]
    public Parameter WavelengthShiftNm { get; set; } = NewWavelengthShift();

    /// <summary>
    /// The data wavelengths (nm, as the data name them) that get <see cref="WavelengthShiftNm"/>; empty: all of them.
    /// See <see cref="WavelengthShiftAppliesTo"/>.
    /// </summary>
    [JsonProperty]
    public List<double> WavelengthShiftWavelengths { get; set; } = new();

    /// <summary>How close (nm) a data wavelength is to one of <see cref="WavelengthShiftWavelengths"/> to be that one.</summary>
    public const double WavelengthShiftMatchNm = 2.0;

    /// <summary>The most data wavelengths some of which can be chosen for the shift (LEDs); data with more (a spectrum)
    /// get it at every wavelength.</summary>
    public const int WavelengthShiftMaxChoices = 12;

    /// <summary>
    /// The wavelength shift applies to the data wavelength <paramref name="dataWavelengthNm"/> of data with
    /// <paramref name="dataWavelengthCount"/> wavelengths in all: to every wavelength when none is chosen or the data
    /// have more than <see cref="WavelengthShiftMaxChoices"/>, otherwise to those within
    /// <see cref="WavelengthShiftMatchNm"/> of a chosen one.
    /// </summary>
    public bool WavelengthShiftAppliesTo(double dataWavelengthNm, int dataWavelengthCount)
    {
        if (WavelengthShiftIsForAll(dataWavelengthCount)) return true;
        foreach (double w in WavelengthShiftWavelengths)
            if (Math.Abs(w - dataWavelengthNm) <= WavelengthShiftMatchNm) return true;
        return false;
    }

    /// <summary>Every wavelength of data with <paramref name="dataWavelengthCount"/> wavelengths gets the shift: none is
    /// chosen, or the data have more than <see cref="WavelengthShiftMaxChoices"/>.</summary>
    public bool WavelengthShiftIsForAll(int dataWavelengthCount) =>
        WavelengthShiftWavelengths is not { Count: > 0 } || dataWavelengthCount > WavelengthShiftMaxChoices;

    /// <summary>The chosen wavelengths as text, rounded to the nm ("368, 445"); null when none is chosen (the shift
    /// applies to every wavelength).</summary>
    public string WavelengthShiftChoiceText() => WavelengthShiftWavelengths is { Count: > 0 } chosen
        ? string.Join(", ", chosen.OrderBy(w => w).Select(w => Math.Round(w).ToString("0", CultureInfo.InvariantCulture)))
        : null;

    /// <summary>The wavelength shift back to its default: 0, not fitted, at every wavelength.</summary>
    public void ResetWavelengthShift()
    {
        WavelengthShiftNm = NewWavelengthShift();
        WavelengthShiftWavelengths = new List<double>();
    }

    private static Parameter NewWavelengthShift() => new("Wavelength shift", 0.0, false, -50.0, 50.0, 0, "nm");

    /// <summary>
    /// When enabled, the fit residual includes the model depolarization (compared against measured
    /// depolarization) alongside N, C, S. The model depolarization arises from depolarizing
    /// features (thickness non-uniformity, angle spread, backside reflection, LED bandwidth), so enabling this is
    /// what lets the fit actually constrain those.
    /// </summary>
    [JsonProperty]
    public bool IncludeDepolarization { get; set; } = false;

    /// <summary>
    /// When enabled, appended intensity datasets — reflectance (R) AND transmittance (T) — participate
    /// in the combined fit. Off = intensity data is shown for comparison but excluded from the fit.
    /// Auto-enabled when any intensity data is loaded/appended.
    /// </summary>
    [JsonProperty]
    public bool IntensityFitEnabled { get; set; } = false;

    /// <summary>
    /// Mueller matrix modeling: the sample's whole Mueller matrix is calculated with the 4×4 method
    /// (Optimize.FullMatrix.cs) and, on a Mueller matrix measurement, the fit is to every measured element instead of
    /// the N, C, S an isotropic sample has. Off: standard modeling, the 2×2 calculation fitted to N, C, S (a layer with
    /// in-plane anisotropy is calculated with the 4×4 method either way: nothing else can). The Analysis window sets
    /// it by the kind of data loaded, on for a Mueller matrix measurement, and its Options list changes it.
    /// </summary>
    [JsonProperty]
    public bool MuellerModeling { get; set; } = false;

    /// <summary>
    /// Films on the BACK surface of the substrate, ordered from the substrate outward
    /// (index 0 touches the substrate; the last touches the ambient below). They only affect the
    /// model while backside reflection is enabled: the backside stack replaces the bare
    /// substrate-ambient Fresnel interface in the backside-reflection calculation. Populated by
    /// Shift+dropping a layer below the substrate in the layer stack.
    /// </summary>
    [JsonProperty]
    public List<LayerModel> BacksideLayers { get; set; } = new();

    /// <summary>
    /// A Mueller element model (a retarder or a polarizer, <see cref="Elements.ElementModel"/>): when set, the Analysis
    /// window's model is that element, fitted to a Mueller matrix measurement, and the layer stack is unused. Null for every
    /// thin-film model.
    /// </summary>
    public Elements.ElementModel Element { get; set; }

    /// <summary>True when the model is a Mueller element model (<see cref="Element"/>).</summary>
    [JsonIgnore]
    public bool IsElement => Element != null;

    public ModelObject()
    {
        Layers = new List<LayerModel>();
    }

    /// <summary>Removes every layer (the model's options are kept).</summary>
    public void Clear() => Layers.Clear();

    /// <summary>
    /// Re-bonds every EMA roughness layer to the layer DIRECTLY BELOW it in the stack. A roughness layer
    /// mixes its underlying layer's material with void, so its coupled constituent must always point at
    /// the layer just beneath it. The coupling index is set once when the roughness is created (to the
    /// then-top layer); if the stack later changes - a film inserted/removed/reordered, or a stale model
    /// loaded from disk - that index must follow, or the roughness silently mixes the WRONG layer (e.g.
    /// rough substrate/glass instead of rough film), corrupting the surface reflection. Idempotent; call
    /// after any structural change or model load.
    /// </summary>
    public void AnchorRoughnessToLayerBelow()
    {
        if (Layers == null) return;
        for (int i = 1; i < Layers.Count; i++)   // index 0 has no layer below it
        {
            if (Layers[i]?.Material is not EMAModel ema || !ema.IsRoughness || ema.Params?.Constituents == null) continue;
            foreach (var c in ema.Params.Constituents)
                if (c != null && !c.IsVoid && c.Material == null && c.CoupledLayerIndex >= 0)   // the "coupled to a layer" constituent
                    c.CoupledLayerIndex = i - 1;
        }
        AnchorInterfacialToNeighbors();   // the other layer kind that is defined by its place in the stack
    }

    /// <summary>
    /// Re-bonds every interfacial layer (<see cref="EMAModel.IsInterfacialLayer"/>, also under a grade) to its
    /// neighbors: constituent 1 is the layer directly below it, constituent 2 the layer directly above. As on the
    /// FS-1, a missing neighbor (the layer is on top, or under the roughness layer, whose own mix reads this layer)
    /// and a neighbor that is itself interfacial count as the ambient (void). Idempotent; runs with
    /// <see cref="AnchorRoughnessToLayerBelow"/> after every structural change and model load.
    /// </summary>
    public void AnchorInterfacialToNeighbors()
    {
        if (Layers == null) return;
        for (int i = 0; i < Layers.Count; i++)
        {
            if (Interfacial(Layers[i]?.Material) is not { } ema) continue;
            var cs = ema.Params.Constituents;
            Bind(cs[0], Mixable(i - 1) ? i - 1 : -1);
            Bind(cs[1], Mixable(i + 1) ? i + 1 : -1);
        }

        bool Mixable(int j) => j >= 0 && j < Layers.Count
            && Layers[j]?.Material is not EMAModel { IsRoughness: true } && Interfacial(Layers[j]?.Material) == null;

        static void Bind(EMAConstituent c, int layer)
        {
            c.Material = null;
            c.DisplayLabel = null;
            c.IsVoid = layer < 0;
            c.CoupledLayerIndex = layer;
        }
    }

    /// <summary>The interfacial mix of a material (itself, or the inner material of a grade), or null.</summary>
    public static EMAModel Interfacial(IMaterialModel material) => material switch
    {
        EMAModel { IsInterfacialLayer: true, Params.Constituents.Count: 2 } e => e,
        GradedModel g => Interfacial(g.Inner),
        _ => null,
    };
}
