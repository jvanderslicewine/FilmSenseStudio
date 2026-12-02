#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Context;
using FilmSenseStudio.Model.Oscillators;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Analysis;

/// <summary>The "Additional Parameters" catalog: quantities computed FROM the model/data at a
/// reference wavelength (results, not fit parameters). Layer-dependent kinds carry a layer index.</summary>
public enum AdditionalParamKind
{
    TotalThickness,
    TotalOpticalThickness,
    OpticalThickness,
    NAtWavelength,
    KAtWavelength,
    RAtWavelength,
    TAtWavelength,
    AvgPolarization,
    Resistivity,
    SheetResistance,
    RetardanceAtWavelength,
    RetardationAtWavelength,
    FastAxisAtWavelength,
    RotaryPowerAtWavelength,
    PolarizerAxisAtWavelength,
    DiattenuationAtWavelength,
    ExtinctionRatioAtWavelength,
    EntranceRetardanceAtWavelength,
    ExitRetardanceAtWavelength,
    EntranceGammaAtWavelength,
    ExitGammaAtWavelength,
}

/// <summary>One Additional Parameter: the kind + (for layer-dependent kinds) the layer + (for
/// wavelength-dependent kinds) the reference wavelength chosen when the entry was added. NaN falls
/// back to the panel's last-used wavelength (entries saved before wavelengths were per-entry).</summary>
public sealed record AdditionalParamDef(AdditionalParamKind Kind, int LayerIndex = -1, bool UserAdded = false, double Wavelength = double.NaN)
{
    /// <summary>LayerIndex meaning "the current model's top layer", resolved at evaluation time.</summary>
    public const int TopLayer = -2;
}

/// <summary>
/// Evaluates the user's Additional Parameters list against the current model and data. Each
/// definition always yields exactly one row (a dash with the reason when not computable), so the
/// displayed list stays aligned with the definitions.
/// </summary>
public static class DerivedQuantities
{
    public sealed record Row(string Name, string Value, string Detail);

    public static bool IsLayerDependent(AdditionalParamKind k) => k
        is AdditionalParamKind.OpticalThickness
        or AdditionalParamKind.NAtWavelength
        or AdditionalParamKind.KAtWavelength
        or AdditionalParamKind.Resistivity
        or AdditionalParamKind.SheetResistance;

    /// <summary>Kinds whose value depends on a reference wavelength — the Add flow asks for it.</summary>
    public static bool NeedsWavelength(AdditionalParamKind k) => k
        is AdditionalParamKind.TotalOpticalThickness
        or AdditionalParamKind.OpticalThickness
        or AdditionalParamKind.NAtWavelength
        or AdditionalParamKind.KAtWavelength
        or AdditionalParamKind.RAtWavelength
        or AdditionalParamKind.TAtWavelength
        || IsElementKind(k);

    /// <summary>The kinds of a Mueller element model (a retarder or a polarizer, <see cref="ModelObject.Element"/>): each at a
    /// wavelength, from the model's continuous functions.</summary>
    public static bool IsElementKind(AdditionalParamKind k) => k
        is AdditionalParamKind.RetardanceAtWavelength
        or AdditionalParamKind.RetardationAtWavelength
        or AdditionalParamKind.FastAxisAtWavelength
        or AdditionalParamKind.RotaryPowerAtWavelength
        or AdditionalParamKind.PolarizerAxisAtWavelength
        or AdditionalParamKind.DiattenuationAtWavelength
        or AdditionalParamKind.ExtinctionRatioAtWavelength
        or AdditionalParamKind.EntranceRetardanceAtWavelength
        or AdditionalParamKind.ExitRetardanceAtWavelength
        or AdditionalParamKind.EntranceGammaAtWavelength
        or AdditionalParamKind.ExitGammaAtWavelength;

    public static string KindLabel(AdditionalParamKind k) => k switch
    {
        AdditionalParamKind.TotalThickness => "Total thickness",
        AdditionalParamKind.TotalOpticalThickness => "Total optical thickness",
        AdditionalParamKind.OpticalThickness => "Optical thickness (n x d)",
        AdditionalParamKind.NAtWavelength => "n at wavelength",
        AdditionalParamKind.KAtWavelength => "k at wavelength",
        AdditionalParamKind.RAtWavelength => "R at wavelength",
        AdditionalParamKind.TAtWavelength => "T at wavelength",
        AdditionalParamKind.AvgPolarization => "Avg. polarization",
        AdditionalParamKind.Resistivity => "Resistivity",
        AdditionalParamKind.SheetResistance => "Sheet resistance",
        AdditionalParamKind.RetardanceAtWavelength => "Retardance at wavelength",
        AdditionalParamKind.RetardationAtWavelength => "Retardation at wavelength",
        AdditionalParamKind.FastAxisAtWavelength => "Fast axis at wavelength",
        AdditionalParamKind.RotaryPowerAtWavelength => "Rotary power at wavelength",
        AdditionalParamKind.PolarizerAxisAtWavelength => "Polarizer axis at wavelength",
        AdditionalParamKind.DiattenuationAtWavelength => "Diattenuation at wavelength",
        AdditionalParamKind.ExtinctionRatioAtWavelength => "Extinction ratio at wavelength",
        AdditionalParamKind.EntranceRetardanceAtWavelength => "Entrance retardance at wavelength",
        AdditionalParamKind.ExitRetardanceAtWavelength => "Exit retardance at wavelength",
        AdditionalParamKind.EntranceGammaAtWavelength => "Entrance γ at wavelength",
        AdditionalParamKind.ExitGammaAtWavelength => "Exit γ at wavelength",
        _ => k.ToString(),
    };

    /// <summary>Label with the ACTUAL reference wavelength baked in ("n at 633 nm").</summary>
    public static string KindLabel(AdditionalParamKind k, double wlNm) => k switch
    {
        AdditionalParamKind.NAtWavelength => $"n at {wlNm:0.#} nm",
        AdditionalParamKind.KAtWavelength => $"k at {wlNm:0.#} nm",
        AdditionalParamKind.RAtWavelength => $"R at {wlNm:0.#} nm",
        AdditionalParamKind.TAtWavelength => $"T at {wlNm:0.#} nm",
        AdditionalParamKind.RetardanceAtWavelength => $"Retardance at {wlNm:0.#} nm",
        AdditionalParamKind.RetardationAtWavelength => $"Retardation at {wlNm:0.#} nm",
        AdditionalParamKind.FastAxisAtWavelength => $"Fast axis at {wlNm:0.#} nm",
        AdditionalParamKind.RotaryPowerAtWavelength => $"Rotary power at {wlNm:0.#} nm",
        AdditionalParamKind.PolarizerAxisAtWavelength => $"Polarizer axis at {wlNm:0.#} nm",
        AdditionalParamKind.DiattenuationAtWavelength => $"Diattenuation at {wlNm:0.#} nm",
        AdditionalParamKind.ExtinctionRatioAtWavelength => $"Extinction ratio at {wlNm:0.#} nm",
        AdditionalParamKind.EntranceRetardanceAtWavelength => $"Entrance retardance at {wlNm:0.#} nm",
        AdditionalParamKind.ExitRetardanceAtWavelength => $"Exit retardance at {wlNm:0.#} nm",
        AdditionalParamKind.EntranceGammaAtWavelength => $"Entrance γ at {wlNm:0.#} nm",
        AdditionalParamKind.ExitGammaAtWavelength => $"Exit γ at {wlNm:0.#} nm",
        _ => KindLabel(k),
    };

    // ---------------- persistence ("Kind:layer;Kind:layer;...") ----------------

    public static string Serialize(IEnumerable<AdditionalParamDef> defs)
        => string.Join(";", defs.Select(d =>
            $"{d.Kind}:{d.LayerIndex}:{(d.UserAdded ? 1 : 0)}:{(double.IsFinite(d.Wavelength) ? d.Wavelength.ToString("R", CultureInfo.InvariantCulture) : string.Empty)}"));

    public static List<AdditionalParamDef> Parse(string text)
    {
        var list = new List<AdditionalParamDef>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var tok in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = tok.Split(':');
            if (parts.Length >= 2
                && Enum.TryParse<AdditionalParamKind>(parts[0], out var kind)
                && int.TryParse(parts[1], out int li))
            {
                bool userAdded = parts.Length >= 3 && parts[2] == "1";
                double wl = double.NaN;
                if (parts.Length >= 4
                    && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double w)
                    && w > 0)
                {
                    wl = w;
                }

                list.Add(new AdditionalParamDef(kind, li, userAdded, wl));
            }
        }

        return list;
    }

    // ---------------- evaluation ----------------

    /// <summary>One evaluated entry as a number (NaN when not computable). <see cref="Unit"/> is "nm" for lengths
    /// (shown in the Options thickness unit), "Ohm-cm" / "Ohm/sq" for the Drude results, empty otherwise.</summary>
    public sealed record Number(string Name, double Value, string Unit);

    private sealed record Result(string Name, string Detail, double Value, string Unit, string Reason = null);

    /// <summary>The Results panel rows: one per definition, a dash with the reason when not computable.</summary>
    public static List<Row> Compute(IReadOnlyList<AdditionalParamDef> defs, ModelObject m,
        EllipsometryData data, double defaultWlNm)
        => Evaluate(defs, m, data, defaultWlNm).Select(r => double.IsFinite(r.Value)
            ? new Row(r.Name, Format(r.Value, r.Unit), r.Detail)
            : double.IsPositiveInfinity(r.Value) && r.Reason != null ? new Row(r.Name, "∞", r.Reason)
            : new Row(r.Name, "—", r.Reason ?? "Not computable with the current model / data")).ToList();

    /// <summary>The same entries as numbers, e.g. to map them over a wafer from each point's fitted model.</summary>
    public static List<Number> ComputeNumbers(IReadOnlyList<AdditionalParamDef> defs, ModelObject m,
        EllipsometryData data, double defaultWlNm)
        => Evaluate(defs, m, data, defaultWlNm).Select(r => new Number(r.Name, r.Value, r.Unit)).ToList();

    private static string Format(double v, string unit) => unit switch
    {
        "nm" => UnitConverter.FormatThickness(v),
        "deg" => $"{v.ToString("0.###", CultureInfo.CurrentCulture)}°",
        "ret nm" => $"{v.ToString("0.###", CultureInfo.CurrentCulture)} nm",
        "Ohm-cm" or "Ohm/sq" => $"{v:0.###E+0} {unit}",
        _ => v.ToString("0.####", CultureInfo.CurrentCulture),
    };

    private static List<Result> Evaluate(IReadOnlyList<AdditionalParamDef> defs, ModelObject m,
        EllipsometryData data, double defaultWlNm)
    {
        var rows = new List<Result>();
        if (defs == null || defs.Count == 0) return rows;

        bool haveModel = m?.Layers is { Count: > 0 };

        double angle = 65.0;
        if (data != null)
        {
            var alist = data.SelectedAngles is { Count: > 0 } ? data.SelectedAngles : data.AnglesOfIncidence;
            if (alist is { Count: > 0 }) angle = alist[0];
        }

        // Per-layer complex index, computed once per DISTINCT reference wavelength (each entry
        // carries its own).
        var nCache = new Dictionary<double, Complex[][]>();
        Complex[][] NFor(double wl)
        {
            if (!haveModel || !(wl > 0)) return null;
            if (nCache.TryGetValue(wl, out var cached)) return cached;

            Complex[][] n;
            try
            {
                n = LayerChain.For(m, new[] { wl }).ComputeAll().N;
            }
            catch
            {
                n = null;   // half-built model: layer-index rows degrade to a dash
            }

            nCache[wl] = n;
            return n;
        }

        foreach (var def in defs)
        {
            double wl = double.IsFinite(def.Wavelength) && def.Wavelength > 0 ? def.Wavelength : defaultWlNm;
            rows.Add(Evaluate(def, m, data, wl, NFor(wl), angle, haveModel && wl > 0));
        }

        return rows;
    }

    private static Result Evaluate(AdditionalParamDef def, ModelObject m, EllipsometryData data,
        double wlNm, Complex[][] n, double angle, bool haveModel)
    {
        string baseName = KindLabel(def.Kind, wlNm);
        if (IsElementKind(def.Kind)) return EvaluateElement(def.Kind, m?.Element, wlNm, baseName);
        bool layerDep = IsLayerDependent(def.Kind);

        LayerModel layer = null;
        int li = def.LayerIndex == AdditionalParamDef.TopLayer && haveModel ? TopLayerIndex(m) : def.LayerIndex;
        if (layerDep)
        {
            if (!haveModel || li < 0 || li >= m.Layers.Count)
                return new Result(baseName, baseName, double.NaN, string.Empty, "The referenced layer no longer exists in the model");
            layer = m.Layers[li];
        }

        // Same convention as the fitted parameters: a compact name with an (L1)-style tag, and
        // a "{layer} — {quantity} (L1)" description — no verbose sentences.
        string tag = !layerDep ? string.Empty : layer.IsSubstrate ? " (sub)" : $" (L{layer.Index})";
        string name = baseName + tag;
        string detail = layerDep ? $"{layer.Name} — {baseName}{tag}" : baseName;
        Result Ok(double v, string unit = "") => new(name, detail, v, unit);

        try
        {
            switch (def.Kind)
            {
                case AdditionalParamKind.TotalThickness:
                {
                    if (!haveModel) break;
                    return Ok(m.Layers.Where(l => !l.IsSubstrate).Sum(l => Math.Max(0, l.Thickness?.Value ?? 0)), "nm");
                }

                case AdditionalParamKind.TotalOpticalThickness:
                {
                    if (!haveModel || n == null) break;
                    double s = 0;
                    for (int l = 0; l < m.Layers.Count; l++)
                        if (!m.Layers[l].IsSubstrate)
                            s += Math.Max(0, m.Layers[l].Thickness?.Value ?? 0) * n[l][0].Real;
                    return Ok(s, "nm");
                }

                case AdditionalParamKind.OpticalThickness:
                {
                    if (n == null) break;
                    return Ok(Math.Max(0, layer.Thickness?.Value ?? 0) * n[li][0].Real, "nm");
                }

                case AdditionalParamKind.NAtWavelength:
                {
                    if (n == null) break;
                    return Ok(n[li][0].Real);
                }

                case AdditionalParamKind.KAtWavelength:
                {
                    if (n == null) break;
                    return Ok(Math.Max(0, -n[li][0].Imaginary));
                }

                case AdditionalParamKind.RAtWavelength:
                {
                    if (!haveModel) break;
                    return Ok(Optimize.ComputeReflectance(m, new[] { wlNm }, new[] { angle })[angle][0]);
                }

                case AdditionalParamKind.TAtWavelength:
                {
                    if (!haveModel || !m.Layers.Any(l => l.IsSubstrate)) break;
                    return Ok(Optimize.ComputeTransmittance(m, new[] { wlNm }, new[] { angle })[angle][0]);
                }

                case AdditionalParamKind.AvgPolarization:
                {
                    if (data?.Depolarization is not { Count: > 0 }) break;
                    double sum = 0;
                    int cnt = 0;
                    foreach (var arr in data.Depolarization)
                    {
                        if (arr == null) continue;
                        foreach (var v in arr)
                            if (double.IsFinite(v)) { sum += v; cnt++; }
                    }

                    if (cnt == 0) break;
                    return Ok(sum / cnt);
                }

                case AdditionalParamKind.Resistivity:
                case AdditionalParamKind.SheetResistance:
                {
                    var mat = layer.Material;
                    if (mat is GradedModel g) mat = g.Inner;
                    var drude = (mat as OscillatorModel)?.Params.Oscillators.OfType<DrudeOscillator>().FirstOrDefault();
                    if (drude == null)
                        return new Result(name, detail, double.NaN, string.Empty, $"'{layer.Name}' has no Drude term (resistivity needs one)");

                    double ep = drude.Ep.Value, br = drude.Br.Value;
                    if (!(ep > 0) || !(br > 0)) break;

                    // rho = hbar * Br / (eps0 * Ep^2 * e)  [Ohm*m], Ep and Br in eV.
                    const double hbar = 1.054571817e-34, eps0 = 8.8541878128e-12, q = 1.602176634e-19;
                    double rhoOhmM = hbar * br / (eps0 * ep * ep * q);

                    if (def.Kind == AdditionalParamKind.Resistivity)
                        return Ok(rhoOhmM * 100, "Ohm-cm");

                    double dM = (layer.Thickness?.Value ?? 0) * 1e-9;
                    if (!(dM > 0)) break;
                    return Ok(rhoOhmM / dM, "Ohm/sq");
                }
            }
        }
        catch
        {
            // Fall through to the dash row.
        }

        return new Result(name, detail, double.NaN, string.Empty);
    }

    /// <summary>An element model's quantity at a wavelength, from its continuous functions (monochromatic).</summary>
    private static Result EvaluateElement(AdditionalParamKind kind, Model.Elements.ElementModel el, double wlNm, string name)
    {
        if (el == null) return new Result(name, name, double.NaN, string.Empty, "Needs a retarder or polarizer model (Model menu)");
        if (!(wlNm > 0)) return new Result(name, name, double.NaN, string.Empty, "Needs a wavelength");
        bool retarder = el.Kind == Model.Elements.ElementKind.Retarder;
        bool hasRetarder = retarder || el.Concept is Model.Elements.PolarizerConcept.RetarderBefore or Model.Elements.PolarizerConcept.RetarderAfter;
        static double Wrap90(double a)
        {
            double w = a % 180;
            if (w > 90) w -= 180;
            if (w <= -90) w += 180;
            return w;
        }
        try
        {
            switch (kind)
            {
                case AdditionalParamKind.RetardanceAtWavelength when hasRetarder:
                    return new Result(name, name + " (the linear retardance δ)", el.Retardance(wlNm), "deg");
                case AdditionalParamKind.RetardationAtWavelength when hasRetarder:
                    return new Result(name, name + " (δ·λ/360°)", el.Retardation(wlNm), "ret nm");
                case AdditionalParamKind.FastAxisAtWavelength when retarder:
                    return new Result(name, name, Wrap90(el.Axis(wlNm)), "deg");
                case AdditionalParamKind.RotaryPowerAtWavelength when retarder:
                    return new Result(name, name + " (the optical rotation ρ)", Wrap90(el.Rotation(wlNm)), "deg");
                case AdditionalParamKind.PolarizerAxisAtWavelength when !retarder:
                    return new Result(name, name, Wrap90(el.Axis(wlNm)), "deg");
                case AdditionalParamKind.DiattenuationAtWavelength:
                    return new Result(name, name + " (|D| of the matrix)", el.Diattenuation(wlNm), string.Empty);
                case AdditionalParamKind.ExtinctionRatioAtWavelength:
                {
                    double er = el.ExtinctionRatio(wlNm);
                    return new Result(name, name + " (Tmax/Tmin)", er, string.Empty,
                        double.IsPositiveInfinity(er) ? "Ideal polarizer: no leak (Tmin = 0)" : null);
                }
                case AdditionalParamKind.EntranceRetardanceAtWavelength when double.IsFinite(el.EntranceRetardance(wlNm)):
                    return new Result(name, name + " (the entrance-face retarder's δ)", el.EntranceRetardance(wlNm), "deg");
                case AdditionalParamKind.ExitRetardanceAtWavelength when double.IsFinite(el.ExitRetardance(wlNm)):
                    return new Result(name, name + " (the exit-face retarder's δ)", el.ExitRetardance(wlNm), "deg");
                case AdditionalParamKind.EntranceGammaAtWavelength when double.IsFinite(el.EntranceGamma(wlNm)):
                    return new Result(name, name + " (Kleim's entrance ellipticity angle, m14 = sin 2γ)", el.EntranceGamma(wlNm), "deg");
                case AdditionalParamKind.ExitGammaAtWavelength when double.IsFinite(el.ExitGamma(wlNm)):
                    return new Result(name, name + " (Kleim's exit ellipticity angle, m41 = sin 2γ)", el.ExitGamma(wlNm), "deg");
            }
        }
        catch
        {
            // the dash row
        }
        return new Result(name, name, double.NaN, string.Empty, $"Not a quantity of this {el.Name.ToLowerInvariant()} model");
    }

    /// <summary>The topmost film (a surface-roughness layer is skipped); the substrate when there is no film.</summary>
    private static int TopLayerIndex(ModelObject m)
    {
        int top = m.Layers.Count - 1;
        if (top > 0 && !m.Layers[top].IsSubstrate && m.Layers[top].Material is EMAModel { IsRoughness: true }) top--;
        return top;
    }
}
