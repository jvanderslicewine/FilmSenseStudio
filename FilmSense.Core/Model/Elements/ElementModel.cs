#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model.Elements;

/// <summary>What a Mueller element model is: the sample of a Mueller matrix measurement as one optical element.</summary>
public enum ElementKind
{
    /// <summary>An ideal retarder with an optical rotation: Rot(ρ)·R(−θ)·M0(δ)·R(θ) (FS-1's Retardance model).</summary>
    Retarder = 0,

    /// <summary>A polarizer, with one of the <see cref="PolarizerConcept"/>s for its non-idealities.</summary>
    Polarizer = 1,
}

/// <summary>How a polarizer model departs from the ideal polarizer: one concept at a time.</summary>
public enum PolarizerConcept
{
    /// <summary>Kleim's imperfect polarizer (J. Opt. Soc. Am. A 11, 2555 (1994), eq. 44) with separate entrance and exit
    /// ellipticities: it passes best the input state of ellipticity angle γin and emits light of ellipticity angle γout
    /// (m14 = sin 2γin, m41 = sin 2γout; to first order Kleim's matrix, with his γA in radians, when the two are equal),
    /// plus the leaky polarizer's incoherent leak ε through the orthogonal states.</summary>
    KleimGamma = 0,

    /// <summary>A leaky polarizer: the blocked axis leaks incoherently, a fraction ε of the passed intensity (no 2·px·py term).</summary>
    Leaky = 1,

    /// <summary>The general (coherent) polarizer with real amplitudes px = 1 and py: (px² + py², px² − py², 2·px·py).</summary>
    General = 2,

    /// <summary>An ideal polarizer with a retarder in front of it (entrance side), its axis offset from the polarizer's.</summary>
    RetarderBefore = 3,

    /// <summary>An ideal polarizer with a retarder behind it (exit side), its axis offset from the polarizer's.</summary>
    RetarderAfter = 4,

    /// <summary>An ideal polarizer between two retarders (entrance and exit faces), each with its own retardance and axis offset.</summary>
    RetarderBoth = 5,
}

/// <summary>How a term of an element model varies with wavelength.</summary>
public enum TermMode
{
    /// <summary>An independent value at every LED.</summary>
    PerLed = 0,

    /// <summary>One value at every wavelength.</summary>
    Constant = 1,

    /// <summary>c0 + c1·(500/λ) + c2·(500/λ)²; for a retardance, the retardation in nm (δ = 360°·R/λ).</summary>
    Smooth = 2,

    /// <summary>c0 + c1·(500/λ) + A·cos(2π·Peaks·u(λ) + φ), u(λ) = (1/λ − 1/λhi)/(1/λlo − 1/λhi) over the model's fringe range:
    /// interference-like fringes, Peaks of them across the range.</summary>
    Fringes = 3,
}

/// <summary>
/// One wavelength-dependent term of an element model (a retardance, an axis, a rotary power, a leakage…): per LED, constant,
/// a smooth series in 500/λ, or fringes. Every mode keeps its own <see cref="Parameter"/>s, so switching modes never loses a
/// setup. A retardance term (<see cref="IsRetardance"/>) is in degrees per LED and constant, and its smooth series is the
/// retardation in nm (δ = 360°·R/λ), so a dispersing waveplate keeps one physical description across the spectrum.
/// </summary>
public sealed class ElementTerm
{
    public const double RefNm = 500.0;

    public string Key { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary>The unit of the term's value: "°", or "" for a ratio.</summary>
    public string Unit { get; set; } = "";

    /// <summary>A retardance: degrees, with the smooth series as a retardation in nm.</summary>
    public bool IsRetardance { get; set; }

    /// <summary>An angle (degrees), wrapped to (−90°, 90°] after a fit (a period of 180°).</summary>
    public bool IsAngle { get; set; }

    public TermMode Mode { get; set; } = TermMode.Constant;

    /// <summary>The modes this term offers.</summary>
    public List<TermMode> Modes { get; set; } = new();

    /// <summary>The polarizer concepts the term belongs to (empty: every concept; and every retarder term).</summary>
    public List<PolarizerConcept> Concepts { get; set; } = new();

    /// <summary>Short help shown with the term.</summary>
    public string Help { get; set; } = "";

    public List<Parameter> PerLed { get; set; } = new();
    public Parameter Constant { get; set; }
    public Parameter C0 { get; set; }
    public Parameter C1 { get; set; }
    public Parameter C2 { get; set; }
    public Parameter Amplitude { get; set; }
    public Parameter Peaks { get; set; }
    public Parameter Phase { get; set; }

    /// <summary>The unit of the series coefficients: "nm" for a retardance, the term's unit otherwise.</summary>
    [JsonIgnore] public string SeriesUnit => IsRetardance ? "nm" : Unit;

    public static ElementTerm Create(string key, string label, string unit, double value, bool fit, TermMode mode, double min, double max,
        bool isRetardance = false, bool isAngle = false, IEnumerable<TermMode> modes = null, IEnumerable<PolarizerConcept> concepts = null,
        string help = "")
    {
        var t = new ElementTerm
        {
            Key = key, Label = label, Unit = unit, IsRetardance = isRetardance, IsAngle = isAngle, Mode = mode, Help = help,
            Modes = (modes ?? new[] { TermMode.PerLed, TermMode.Constant, TermMode.Smooth, TermMode.Fringes }).ToList(),
            Concepts = (concepts ?? Array.Empty<PolarizerConcept>()).ToList(),
        };
        string su = isRetardance ? "nm" : unit;
        t.Constant = new Parameter(key, value, fit, min, max, 0, unit);
        // A retardance's series starts as the retardation of the same retardance at 500 nm.
        double c0 = isRetardance ? value / 360.0 * RefNm : value;
        double smin = isRetardance ? -100000 : min, smax = isRetardance ? 100000 : max;
        t.C0 = new Parameter($"{key}.c0", c0, fit, smin, smax, 0, su);
        t.C1 = new Parameter($"{key}.c1", 0, false, isRetardance ? -100000 : -1000, isRetardance ? 100000 : 1000, 0, su);
        t.C2 = new Parameter($"{key}.c2", 0, isRetardance && fit, isRetardance ? -100000 : -1000, isRetardance ? 100000 : 1000, 0, su);
        double ampMax = isAngle ? 90 : Math.Max(Math.Abs(max), Math.Abs(min));
        t.Amplitude = new Parameter($"{key}.amp", 0, fit, -ampMax, ampMax, 0, unit);
        t.Peaks = new Parameter($"{key}.peaks", 0, fit, 0, 25, 0.25, "");
        t.Phase = new Parameter($"{key}.phase", 0, fit, -360, 360, 0, "°");
        return t;
    }

    /// <summary>Makes <see cref="PerLed"/> one parameter per LED of <paramref name="wavelengths"/> (from the values at the LEDs
    /// before, <paramref name="old"/>: kept where the count is the same, otherwise read off at the new wavelengths).</summary>
    public void SyncLeds(double[] wavelengths, double[] old, ElementModel owner)
    {
        if (PerLed.Count == wavelengths.Length) return;
        var values = wavelengths.Select(w => PerLed.Count > 0 && old.Length == PerLed.Count ? Interpolate(old, PerLed.Select(p => p.Value).ToArray(), w)
            : Value(w, -1, owner)).ToArray();
        bool fit = PerLed.Any(p => p.Fit) || (PerLed.Count == 0 && Constant.Fit);
        double min = PerLed.Count > 0 ? PerLed[0].Min : Constant.Min, max = PerLed.Count > 0 ? PerLed[0].Max : Constant.Max;
        PerLed = values.Select((v, i) => new Parameter($"{Key}@{i}", v, fit, min, max, 0, Unit)).ToList();
    }

    /// <summary>The parameters the current mode uses, in display order.</summary>
    public IEnumerable<Parameter> Active()
    {
        switch (Mode)
        {
            case TermMode.PerLed: foreach (var p in PerLed) yield return p; break;
            case TermMode.Constant: yield return Constant; break;
            case TermMode.Smooth: yield return C0; yield return C1; yield return C2; break;
            default:
                yield return C0; yield return C1; yield return Amplitude; yield return Peaks; yield return Phase;
                break;
        }
    }

    /// <summary>The value (degrees for an angle or a retardance) at <paramref name="lambdaNm"/>; <paramref name="led"/> ≥ 0 picks
    /// that LED's own value in per-LED mode (otherwise the per-LED values are joined linearly in wavelength).</summary>
    public double Value(double lambdaNm, int led, ElementModel owner)
    {
        switch (Mode)
        {
            case TermMode.PerLed:
                if (PerLed.Count == 0) return Constant.Value;
                if (led >= 0 && led < PerLed.Count) return PerLed[led].Value;
                return Interpolate(owner.LedWavelengths, PerLed.Select(p => p.Value).ToArray(), lambdaNm);
            case TermMode.Constant:
                return Constant.Value;
            case TermMode.Smooth:
            {
                double x = RefNm / lambdaNm;
                double v = C0.Value + C1.Value * x + C2.Value * x * x;
                return IsRetardance ? 360.0 * v / lambdaNm : v;
            }
            default:
            {
                double x = RefNm / lambdaNm;
                double peaks = owner != null ? owner.PeaksFor(this) : Peaks.Value;
                double u = owner != null ? owner.FringeU(lambdaNm) : 0;
                double v = C0.Value + C1.Value * x + Amplitude.Value * Math.Cos(2 * Math.PI * peaks * u + Phase.Value * Math.PI / 180);
                return IsRetardance ? 360.0 * v / lambdaNm : v;
            }
        }
    }

    /// <summary>Switches mode, carrying the values at the LEDs over: per LED takes them, constant their mean, smooth a
    /// least-squares series through them (the coefficients that fit), fringes their mean as the offset with no fringes yet
    /// (the fit's search over Peaks finds them).</summary>
    public void SetMode(TermMode mode, ElementModel owner)
    {
        if (mode == Mode || !Modes.Contains(mode)) return;
        var w = owner.LedWavelengths;
        var v = w.Select((x, i) => Value(x, i, owner)).ToArray();
        bool fit = Active().Any(p => p.Fit);
        double mean = v.Length > 0 ? (IsAngle ? AngleMean(v) : v.Average()) : Constant.Value;
        switch (mode)
        {
            case TermMode.PerLed:
                if (PerLed.Count != w.Length) SyncLeds(w, Array.Empty<double>(), owner);
                for (int i = 0; i < PerLed.Count && i < v.Length; i++) { PerLed[i].Value = v[i]; PerLed[i].Fit = fit; }
                break;
            case TermMode.Constant:
                Constant.Value = mean;
                Constant.Fit = fit;
                break;
            case TermMode.Smooth:
            {
                var y = IsRetardance ? v.Select((d, i) => d * w[i] / 360.0).ToArray() : v;
                C0.Fit = fit;
                C1.Fit = fit && !IsRetardance;   // an angle: c0 + c1·(500/λ); a retardation: Cauchy-like c0 + c2·(500/λ)²
                C2.Fit = fit && IsRetardance;
                FitSeries(w, y);
                break;
            }
            default:
                C0.Value = IsRetardance ? mean * RefNm / 360.0 : mean;
                C0.Fit = fit;
                C1.Value = 0;
                C1.Fit = false;
                Amplitude.Value = 0;
                Amplitude.Fit = fit;
                Peaks.Fit = fit;
                Phase.Value = 0;
                Phase.Fit = fit;
                break;
        }
        Mode = mode;
    }

    /// <summary>Least squares of the series coefficients that fit (c0 always) through (λ, y).</summary>
    private void FitSeries(double[] w, double[] y)
    {
        var coeffs = new[] { C0, C1, C2 };
        var used = Enumerable.Range(0, 3).Where(k => k == 0 || coeffs[k].Fit).ToArray();
        foreach (var k in Enumerable.Range(0, 3).Except(used)) coeffs[k].Value = 0;
        int m = used.Length;
        if (y.Length == 0) return;
        var a = new double[m, m + 1];
        for (int i = 0; i < y.Length; i++)
        {
            double x = RefNm / w[i];
            for (int r = 0; r < m; r++)
            {
                for (int c = 0; c < m; c++) a[r, c] += Math.Pow(x, used[r] + used[c]);
                a[r, m] += Math.Pow(x, used[r]) * y[i];
            }
        }
        var sol = ElementMath.Solve(a, m);
        for (int r = 0; r < m; r++) if (sol != null && double.IsFinite(sol[r])) coeffs[used[r]].Value = sol[r];
    }

    /// <summary>The mean of angles with a period of 180° (an axis): the circular mean of the doubled angles, halved, so a set
    /// around ±90° doesn't average to 0.</summary>
    internal static double AngleMean(double[] v)
    {
        double s = 0, c = 0;
        foreach (var x in v) { s += Math.Sin(2 * x * Math.PI / 180); c += Math.Cos(2 * x * Math.PI / 180); }
        return Math.Atan2(s, c) * 90 / Math.PI;
    }

    /// <summary>(<paramref name="xs"/>, <paramref name="ys"/>) joined linearly at <paramref name="x"/>, the end values beyond.</summary>
    internal static double Interpolate(double[] xs, double[] ys, double x)
    {
        int n = Math.Min(xs.Length, ys.Length);
        if (n == 0) return double.NaN;
        var order = Enumerable.Range(0, n).OrderBy(i => xs[i]).ToArray();
        if (x <= xs[order[0]]) return ys[order[0]];
        for (int k = 1; k < n; k++)
        {
            int i0 = order[k - 1], i1 = order[k];
            if (x > xs[i1]) continue;
            double t = xs[i1] == xs[i0] ? 0 : (x - xs[i0]) / (xs[i1] - xs[i0]);
            return ys[i0] + t * (ys[i1] - ys[i0]);
        }
        return ys[order[^1]];
    }

    public ElementTerm Clone()
    {
        var t = (ElementTerm)MemberwiseClone();
        t.Modes = Modes.ToList();
        t.Concepts = Concepts.ToList();
        t.PerLed = PerLed.Select(p => p.DeepClone()).ToList();
        t.Constant = Constant?.DeepClone();
        t.C0 = C0?.DeepClone();
        t.C1 = C1?.DeepClone();
        t.C2 = C2?.DeepClone();
        t.Amplitude = Amplitude?.DeepClone();
        t.Peaks = Peaks?.DeepClone();
        t.Phase = Phase?.DeepClone();
        return t;
    }
}

/// <summary>
/// A Mueller element model: the sample of a Mueller matrix measurement as one optical element, a retarder or a polarizer,
/// whose terms vary with wavelength per LED, as constants, as smooth series or as fringes (<see cref="ElementTerm"/>). It is the
/// Analysis window's model while <see cref="ModelObject.Element"/> holds it (the layer stack is then unused). Its matrix at a
/// wavelength is normalized (m11 = 1); at an LED the fit averages it over the LED's band (<see cref="LedBandwidth"/>).
/// <para>
/// Conventions (those of FS Studio's other Mueller models): an element at azimuth θ is R(−θ)·M0·R(θ) with
/// R(θ) = [[1, 0, 0, 0], [0, cos2θ, sin2θ, 0], [0, −sin2θ, cos2θ, 0], [0, 0, 0, 1]]; a linear retarder with its fast axis on x
/// has m33 = m44 = cosδ, m34 = sinδ, m43 = −sinδ; a rotation ρ turns the polarization's azimuth by +ρ (R(−ρ)). The retarder is
/// Rot(ρ)·R(−θ)·M0(δ, D, P)·R(θ) (FS-1's Retardance model: its Rot1 = θ, Ret = δ, Rot2 = ρ).
/// </para>
/// </summary>
public sealed class ElementModel
{
    public ElementKind Kind { get; set; }
    public PolarizerConcept Concept { get; set; } = PolarizerConcept.KleimGamma;
    public List<ElementTerm> Terms { get; set; } = new();

    /// <summary>The LEDs' peak wavelengths the per-LED values belong to.</summary>
    public double[] LedWavelengths { get; set; } = Array.Empty<double>();

    /// <summary>The wavelength range the fringes' Peaks count across (by default the LEDs' range when the model was made).</summary>
    public double FringeLoNm { get; set; } = 369;
    public double FringeHiNm { get; set; } = 950;

    /// <summary>The rotary power's fringes use the fast axis's Peaks (a compound plate's axis and rotation swing together).</summary>
    public bool SharePeaks { get; set; } = true;

    /// <summary>The model at an LED is averaged over the LED's band (fringes faster than the band wash out as they do in
    /// the measurement).</summary>
    public bool LedBandwidth { get; set; } = true;

    public const string RetardanceKey = "Ret", AxisKey = "Axis", RotationKey = "Rot", DiattenuationKey = "D", PolarizationKey = "P";
    public const string GammaInKey = "GIn", GammaOutKey = "GOut", LeakKey = "Leak", PyKey = "Py", PlateRetKey = "PRet", PlateOffsetKey = "POff";

    /// <summary>Kleim γ's coherent leak a = a′ + i·a″: the blocked axis's amplitude that keeps its phase with the passed light.</summary>
    public const string CoherentReKey = "CohRe", CoherentImKey = "CohIm";

    /// <summary>The retarder + polarizer + retarder concept's two retarders: entrance (before the polarizer) and exit (after it).</summary>
    public const string InRetKey = "InRet", InOffsetKey = "InOff", OutRetKey = "OutRet", OutOffsetKey = "OutOff";

    [JsonIgnore] public string Name => Kind == ElementKind.Retarder ? "Retarder" : "Polarizer";

    public static string ConceptName(PolarizerConcept c) => c switch
    {
        PolarizerConcept.KleimGamma => "Kleim γ (entrance and exit ellipticity) + leak",
        PolarizerConcept.Leaky => "Leaky polarizer (incoherent leak)",
        PolarizerConcept.General => "General polarizer (px, py)",
        PolarizerConcept.RetarderBefore => "Polarizer + retarder before",
        PolarizerConcept.RetarderAfter => "Polarizer + retarder after",
        PolarizerConcept.RetarderBoth => "Retarder + polarizer + retarder",
        _ => c.ToString(),
    };

    public static string ConceptHelp(PolarizerConcept c) => c switch
    {
        PolarizerConcept.KleimGamma => "Kleim's imperfect polarizer with an entrance and an exit ellipticity, and a leak: it passes "
            + "best the input state of ellipticity angle γin and emits light of ellipticity angle γout (degrees). Its blocked axis "
            + "leaks a fraction ε of the intensity incoherently (through the orthogonal states: no m33, m44) and an amplitude "
            + "a = a′ + i·a″ coherently (Jones diag(1, a), Hauge's complex leakage: m33 = m44 ≈ 2a′, m34 = −m43 ≈ 2a″ in the "
            + "polarizer's frame). Without leak, M = s_out·s_inᵀ with s = (1, cos 2γ, 0, sin 2γ): m14 = sin 2γin, m41 = sin 2γout, "
            + "Kleim's matrix (JOSA A 11, 2555, 1994) to first order, his γA being the same angle in radians when γin = γout. "
            + "|D| = (1 − ε − |a|²)/(1 + ε + |a|²), so the extinction ratio is 1/(ε + |a|²). With γ = 0 and a = 0 it is the leaky "
            + "polarizer. A thin birefringent face layer of retardance δ at 45° gives γ = δ/2. γin shows only in the fourth column "
            + "(a source-waveplate run).",
        PolarizerConcept.Leaky => "The blocked axis leaks incoherently, a fraction ε of the passed intensity: m12 = (1 − ε)/(1 + ε), "
            + "m22 = 1 and no m33, m44 (the leak carries no phase relation to the passed light).",
        PolarizerConcept.General => "Real amplitudes px = 1 and py: m11 ∝ px² + py², m12 ∝ px² − py², m33 = m44 ∝ 2·px·py.",
        PolarizerConcept.RetarderBefore => "An ideal polarizer with a linear retarder on its entrance side, its axis offset from the "
            + "polarizer's: ellipticity in the diattenuation (m14).",
        PolarizerConcept.RetarderAfter => "An ideal polarizer with a linear retarder on its exit side, its axis offset from the "
            + "polarizer's: ellipticity in the polarizance (m41).",
        PolarizerConcept.RetarderBoth => "An ideal polarizer between two linear retarders, one on each face (a polarizer film between "
            + "birefringent layers), each with its own retardance and axis offset from the polarizer's: the entrance one puts "
            + "ellipticity in the diattenuation (m14), the exit one in the polarizance (m41). " + RetarderBothLimit,
        _ => "",
    };

    /// <summary>Why retarder + polarizer + retarder can't fit its axis, both offsets and both retardances together (the fit
    /// refuses that set-up with this).</summary>
    public const string RetarderBothLimit = "The matrix fixes only the two face states: the axis, both axis offsets and both "
        + "retardances can't all be fitted (hold the axis or one axis offset).";

    public ElementTerm Term(string key) => Terms.FirstOrDefault(t => t.Key == key);

    /// <summary>The terms the model uses now (a polarizer: its axis and the current concept's).</summary>
    [JsonIgnore]
    public IEnumerable<ElementTerm> ActiveTerms => Terms.Where(t => Kind == ElementKind.Retarder || t.Concepts.Count == 0 || t.Concepts.Contains(Concept));

    /// <summary>A new retarder: retardance as a retardation series (c0 + c2), one fast axis, one rotary power.</summary>
    public static ElementModel CreateRetarder(double[] ledWavelengths)
    {
        var m = new ElementModel { Kind = ElementKind.Retarder };
        var all = new[] { TermMode.PerLed, TermMode.Constant, TermMode.Smooth, TermMode.Fringes };
        var noFringes = new[] { TermMode.PerLed, TermMode.Constant, TermMode.Smooth };
        m.Terms.Add(ElementTerm.Create(RetardanceKey, "Retardance", "°", 90, true, TermMode.Smooth, -100000, 100000, isRetardance: true, modes: noFringes,
            help: "The linear retardance δ of the fast axis over the slow one. Smooth: the retardation R(λ) = c0 + c1·(500/λ) + c2·(500/λ)² in nm, δ = 360°·R/λ."));
        m.Terms.Add(ElementTerm.Create(AxisKey, "Fast axis", "°", 0, true, TermMode.Constant, -360, 360, isAngle: true, modes: all,
            help: "The fast axis θ, in the source polarizer's angles."));
        m.Terms.Add(ElementTerm.Create(RotationKey, "Rotary power", "°", 0, true, TermMode.Constant, -180, 180, isAngle: true, modes: all,
            help: "The optical rotation ρ after the retarder: the polarization's azimuth turns by +ρ."));
        m.Terms.Add(ElementTerm.Create(DiattenuationKey, "Diattenuation", "", 0, false, TermMode.Constant, -1, 1, modes: noFringes,
            help: "Optional: D = (Tfast − Tslow)/(Tfast + Tslow) along the axes (0 = the ideal retarder)."));
        // Fitted by default, smooth in wavelength (c0 + c1·500/λ), as FS-1's Retardance model fits its P: a real plate depolarizes
        // a little (the zero-order plate on fs50: 0.996 at 369 nm to 0.981 at 950 nm), and left out that misfit inflates every
        // other error bar several times.
        // P may go up to 1.2: above 1 the matrix isn't physical (it over-polarizes), but it can take up a calibration scale error.
        m.Terms.Add(ElementTerm.Create(PolarizationKey, "Polarization", "", 1, true, TermMode.Smooth, 0, 1.2, modes: noFringes,
            help: "The retarding block's scale P (1 = no depolarization): the part of the light across the fast and slow axes "
                + "that keeps its phase (a spread of retardance over the beam or the band depolarizes it). FS-1's Retardance model: "
                + "RetP = P·√(1 − D²), N = −D. Above 1 isn't physical, but can take up a calibration scale error."));
        m.Term(PolarizationKey).C1.Fit = true;
        m.SetLeds(ledWavelengths);
        return m;
    }

    /// <summary>A new polarizer: Kleim γ, one axis.</summary>
    public static ElementModel CreatePolarizer(double[] ledWavelengths)
    {
        var m = new ElementModel { Kind = ElementKind.Polarizer, Concept = PolarizerConcept.KleimGamma };
        var all = new[] { TermMode.PerLed, TermMode.Constant, TermMode.Smooth, TermMode.Fringes };
        var noFringes = new[] { TermMode.PerLed, TermMode.Constant, TermMode.Smooth };
        m.Terms.Add(ElementTerm.Create(AxisKey, "Axis", "°", 0, true, TermMode.Constant, -360, 360, isAngle: true, modes: all,
            help: "The transmission axis θ, in the source polarizer's angles."));
        // Ellipticity angles in degrees (Kleim's γA is the same angle in radians); ±44.9° is just inside ±45° (circular).
        m.Terms.Add(ElementTerm.Create(GammaInKey, "Entrance γ", "°", 0, true, TermMode.Constant, -44.9, 44.9, modes: noFringes,
            concepts: new[] { PolarizerConcept.KleimGamma },
            help: "The ellipticity angle of the input state the polarizer passes best: m14 = sin 2γ. It shows only in the fourth "
                + "column, so a run without the source waveplate holds it."));
        m.Terms.Add(ElementTerm.Create(GammaOutKey, "Exit γ", "°", 0, true, TermMode.Constant, -44.9, 44.9, modes: noFringes,
            concepts: new[] { PolarizerConcept.KleimGamma },
            help: "The ellipticity angle of the light the polarizer emits: m41 = sin 2γ."));
        m.Terms.Add(ElementTerm.Create(LeakKey, "Leak ε", "", 0.001, true, TermMode.Constant, 0, 1, modes: noFringes,
            concepts: new[] { PolarizerConcept.Leaky, PolarizerConcept.KleimGamma },
            help: "The leaked intensity over the passed one (1/extinction ratio), incoherent."));
        // The coherent part of the leak is what gives m33 = m44 (an incoherent leak carries no phase, so it gives neither); a
        // sheet polarizer's leak is mostly incoherent (its phase varies across the band and the beam), so a stays small.
        m.Terms.Add(ElementTerm.Create(CoherentReKey, "Coherent leak a′", "", 0, true, TermMode.Constant, -0.5, 0.5, modes: noFringes,
            concepts: new[] { PolarizerConcept.KleimGamma },
            help: "The real part of the blocked axis's coherent amplitude a (Jones diag(1, a) in the polarizer's frame, Hauge's "
                + "complex leakage): m33 = m44 ≈ 2a′. Its intensity |a|² adds to the incoherent leak ε."));
        m.Terms.Add(ElementTerm.Create(CoherentImKey, "Coherent leak a″", "", 0, false, TermMode.Constant, -0.5, 0.5, modes: noFringes,
            concepts: new[] { PolarizerConcept.KleimGamma },
            help: "The imaginary part of a: a phase between the axes, m34 = −m43 ≈ 2a″ in the polarizer's frame (held at 0 by default)."));
        m.Terms.Add(ElementTerm.Create(PyKey, "py", "", 0.03, true, TermMode.Constant, -1, 1, modes: noFringes,
            concepts: new[] { PolarizerConcept.General }, help: "The blocked axis's amplitude transmission with px = 1 (py² = 1/extinction ratio)."));
        // The retarder's effect is (to first order) δ·sin 2Δθ: with both free a small retardance and its offset trade off, and an
        // offset near 0 lets δ wander (the polarizer's light is then the retarder's eigenstate). So Δθ starts at 45° (the most
        // ellipticity per δ) and is held; free it to fit it once δ is known.
        m.Terms.Add(ElementTerm.Create(PlateRetKey, "Retardance", "°", 1, true, TermMode.Constant, -180, 180, isRetardance: true, modes: noFringes,
            concepts: new[] { PolarizerConcept.RetarderBefore, PolarizerConcept.RetarderAfter },
            help: "The retarder's linear retardance. Smooth: its retardation in nm, δ = 360°·R/λ (a thin birefringent layer: R constant, δ ∝ 1/λ)."));
        m.Terms.Add(ElementTerm.Create(PlateOffsetKey, "Axis offset", "°", 45, false, TermMode.Constant, -90, 90, isAngle: true, modes: noFringes,
            concepts: new[] { PolarizerConcept.RetarderBefore, PolarizerConcept.RetarderAfter },
            help: "The retarder's fast axis from the polarizer's axis (held at 45° by default: with a small retardance only δ·sin 2Δθ shows)."));
        // Retarder + polarizer + retarder: the same two terms for each face (offsets held at 45° for the same reason).
        var both = new[] { PolarizerConcept.RetarderBoth };
        m.Terms.Add(ElementTerm.Create(InRetKey, "Entrance retardance", "°", 1, true, TermMode.Constant, -180, 180, isRetardance: true, modes: noFringes,
            concepts: both, help: "The entrance-face retarder's linear retardance (the light meets it before the polarizer). Smooth: its "
                + "retardation in nm, δ = 360°·R/λ."));
        m.Terms.Add(ElementTerm.Create(InOffsetKey, "Entrance axis offset", "°", 45, false, TermMode.Constant, -90, 90, isAngle: true, modes: noFringes,
            concepts: both, help: "The entrance retarder's fast axis from the polarizer's axis (held at 45° by default). " + RetarderBothLimit));
        m.Terms.Add(ElementTerm.Create(OutRetKey, "Exit retardance", "°", 1, true, TermMode.Constant, -180, 180, isRetardance: true, modes: noFringes,
            concepts: both, help: "The exit-face retarder's linear retardance (after the polarizer). Smooth: its retardation in nm, δ = 360°·R/λ."));
        m.Terms.Add(ElementTerm.Create(OutOffsetKey, "Exit axis offset", "°", 45, false, TermMode.Constant, -90, 90, isAngle: true, modes: noFringes,
            concepts: both, help: "The exit retarder's fast axis from the polarizer's axis (held at 45° by default). " + RetarderBothLimit));
        m.SetLeds(ledWavelengths);
        return m;
    }

    /// <summary>The LEDs the per-LED values belong to (and, the first time, the fringe range): values move with them.</summary>
    public void SetLeds(double[] ledWavelengths)
    {
        if (ledWavelengths == null || ledWavelengths.Length == 0) return;
        var old = LedWavelengths;
        foreach (var t in Terms) t.SyncLeds(ledWavelengths, old, this);
        bool first = old.Length == 0;
        LedWavelengths = ledWavelengths.ToArray();
        if (first)
        {
            FringeLoNm = Math.Floor(ledWavelengths.Min());
            FringeHiNm = Math.Ceiling(ledWavelengths.Max());
        }
    }

    /// <summary>u(λ) = (1/λ − 1/λhi)/(1/λlo − 1/λhi): 1 at the fringe range's short end, 0 at its long end.</summary>
    public double FringeU(double lambdaNm) => (1 / lambdaNm - 1 / FringeHiUsed) / FringeSpan;

    /// <summary>1/λlo − 1/λhi (1/nm) over the fringe range as the fringes use it (a saved range that isn't one, lo ≤ 0 or
    /// hi ≤ lo, read as 369 nm and lo + 1 nm): a fringe term's period near λ is λ²·span/Peaks.</summary>
    [JsonIgnore] public double FringeSpan => 1 / FringeLoUsed - 1 / FringeHiUsed;

    private double FringeLoUsed => FringeLoNm > 0 ? FringeLoNm : 369;
    private double FringeHiUsed => FringeHiNm > FringeLoUsed ? FringeHiNm : FringeLoUsed + 1;

    /// <summary>The Peaks a fringe term uses: its own, or (shared) the fast axis's.</summary>
    public double PeaksFor(ElementTerm t) => PeaksFollow(t) is { } src ? src.Peaks.Value : t.Peaks.Value;

    /// <summary>The term whose Peaks <paramref name="t"/> follows (the retarder's fast axis, for the rotary power with
    /// <see cref="SharePeaks"/> while both are fringes); null when it has its own.</summary>
    public ElementTerm PeaksFollow(ElementTerm t)
    {
        if (!SharePeaks || Kind != ElementKind.Retarder || t.Key != RotationKey || t.Mode != TermMode.Fringes) return null;
        var axis = Term(AxisKey);
        return axis is { Mode: TermMode.Fringes } ? axis : null;
    }

    private double V(string key, double lambdaNm, int led, double fallback)
    {
        var t = Term(key);
        return t == null ? fallback : t.Value(lambdaNm, led, this);
    }

    /// <summary>Retardance δ (degrees) at a wavelength (the retarder's; a polarizer's retarder for the one-retarder concepts; NaN
    /// for retarder + polarizer + retarder, which has two: <see cref="EntranceRetardance"/>, <see cref="ExitRetardance"/>, and
    /// for the leakage concepts, which have none).</summary>
    public double Retardance(double lambdaNm, int led = -1) =>
        Kind == ElementKind.Retarder ? V(RetardanceKey, lambdaNm, led, 0)
        : Concept is PolarizerConcept.RetarderBefore or PolarizerConcept.RetarderAfter ? V(PlateRetKey, lambdaNm, led, 0)
        : double.NaN;

    /// <summary>A polarizer's entrance-face retardance (degrees): retarder before, or retarder + polarizer + retarder; NaN otherwise.</summary>
    public double EntranceRetardance(double lambdaNm, int led = -1) => Kind != ElementKind.Polarizer ? double.NaN : Concept switch
    {
        PolarizerConcept.RetarderBefore => V(PlateRetKey, lambdaNm, led, 0),
        PolarizerConcept.RetarderBoth => V(InRetKey, lambdaNm, led, 0),
        _ => double.NaN,
    };

    /// <summary>A polarizer's exit-face retardance (degrees): retarder after, or retarder + polarizer + retarder; NaN otherwise.</summary>
    public double ExitRetardance(double lambdaNm, int led = -1) => Kind != ElementKind.Polarizer ? double.NaN : Concept switch
    {
        PolarizerConcept.RetarderAfter => V(PlateRetKey, lambdaNm, led, 0),
        PolarizerConcept.RetarderBoth => V(OutRetKey, lambdaNm, led, 0),
        _ => double.NaN,
    };

    /// <summary>Kleim γ's entrance ellipticity angle γin (degrees); NaN for the other concepts.</summary>
    public double EntranceGamma(double lambdaNm, int led = -1) =>
        Kind == ElementKind.Polarizer && Concept == PolarizerConcept.KleimGamma ? V(GammaInKey, lambdaNm, led, 0) : double.NaN;

    /// <summary>Kleim γ's exit ellipticity angle γout (degrees); NaN for the other concepts.</summary>
    public double ExitGamma(double lambdaNm, int led = -1) =>
        Kind == ElementKind.Polarizer && Concept == PolarizerConcept.KleimGamma ? V(GammaOutKey, lambdaNm, led, 0) : double.NaN;

    /// <summary>Adds any term this build's models have that an older saved model lacks (e.g. a polarizer made before a concept
    /// existed), and any part an existing term lacks (a parameter, its modes, its concepts), from a new model of the same kind
    /// at the same LEDs; what a term has is kept as it is.</summary>
    public bool EnsureTerms()
    {
        var template = Kind == ElementKind.Retarder ? CreateRetarder(LedWavelengths) : CreatePolarizer(LedWavelengths);
        bool added = false;
        foreach (var t in template.Terms)
        {
            var own = Term(t.Key);
            if (own == null)
            {
                Terms.Add(t);
                added = true;
                continue;
            }
            Parameter Fill(Parameter p, Parameter from)
            {
                if (p != null) return p;
                added = true;
                return from;
            }
            own.Constant = Fill(own.Constant, t.Constant);
            own.C0 = Fill(own.C0, t.C0);
            own.C1 = Fill(own.C1, t.C1);
            own.C2 = Fill(own.C2, t.C2);
            own.Amplitude = Fill(own.Amplitude, t.Amplitude);
            own.Peaks = Fill(own.Peaks, t.Peaks);
            own.Phase = Fill(own.Phase, t.Phase);
            own.PerLed ??= new List<Parameter>();
            if (own.Modes is not { Count: > 0 }) { own.Modes = t.Modes; added = true; }
            // Which concepts a term belongs to is this build's definition, not the user's setup (the leak joined Kleim γ).
            if (own.Concepts == null || !own.Concepts.SequenceEqual(t.Concepts)) { own.Concepts = t.Concepts.ToList(); added = true; }
        }
        // A term of a concept that no longer exists (the Hauge γ′, γ″ an earlier build saved under concept 0, now Kleim γ)
        // would otherwise show among the active terms.
        if (Terms.RemoveAll(t => template.Term(t.Key) == null) > 0) added = true;
        // Terms added to an older model go to the end: put them back in this build's order (the editor shows them in it).
        var order = template.Terms.Select(t => t.Key).ToList();
        var sorted = Terms.OrderBy(t => order.IndexOf(t.Key)).ToList();
        if (!sorted.SequenceEqual(Terms)) { Terms = sorted; added = true; }
        return added;
    }

    // A model read from a file (a project or model saved by an earlier build) gets what this build's terms have.
    [OnDeserialized]
    private void OnDeserialized(StreamingContext context) => EnsureTerms();

    /// <summary>Retardation R = δ·λ/360° (nm).</summary>
    public double Retardation(double lambdaNm, int led = -1) => Retardance(lambdaNm, led) * lambdaNm / 360.0;

    /// <summary>The fast axis (retarder) or the transmission axis (polarizer), degrees.</summary>
    public double Axis(double lambdaNm, int led = -1) => V(AxisKey, lambdaNm, led, 0);

    /// <summary>The rotary power ρ (degrees; the retarder's).</summary>
    public double Rotation(double lambdaNm, int led = -1) => Kind == ElementKind.Retarder ? V(RotationKey, lambdaNm, led, 0) : 0;

    /// <summary>The normalized matrix (m11 = 1) at <paramref name="lambdaNm"/> (monochromatic); <paramref name="led"/> ≥ 0 uses that
    /// LED's own values for the per-LED terms.</summary>
    public double[,] Matrix(double lambdaNm, int led = -1)
    {
        double[,] m;
        if (Kind == ElementKind.Retarder)
        {
            double d = V(RetardanceKey, lambdaNm, led, 0), th = V(AxisKey, lambdaNm, led, 0), rho = V(RotationKey, lambdaNm, led, 0);
            double di = V(DiattenuationKey, lambdaNm, led, 0), p = V(PolarizationKey, lambdaNm, led, 1);
            m = ElementMath.Mul(ElementMath.Rotator(rho), ElementMath.AtAzimuth(ElementMath.Retarder(d, di, p), th));
        }
        else
        {
            double th = V(AxisKey, lambdaNm, led, 0);
            switch (Concept)
            {
                // A leak below 0 would over-polarize (|D| > 1): a smooth or per-LED leak that dips under 0 counts as none.
                case PolarizerConcept.KleimGamma:
                    m = ElementMath.AtAzimuth(ElementMath.KleimPolarizer(V(GammaInKey, lambdaNm, led, 0), V(GammaOutKey, lambdaNm, led, 0),
                        Math.Max(0, V(LeakKey, lambdaNm, led, 0)), V(CoherentReKey, lambdaNm, led, 0), V(CoherentImKey, lambdaNm, led, 0)), th);
                    break;
                case PolarizerConcept.Leaky:
                    m = ElementMath.AtAzimuth(ElementMath.LeakyPolarizer(Math.Max(0, V(LeakKey, lambdaNm, led, 0))), th);
                    break;
                case PolarizerConcept.General:
                    m = ElementMath.AtAzimuth(ElementMath.GeneralPolarizer(V(PyKey, lambdaNm, led, 0)), th);
                    break;
                case PolarizerConcept.RetarderBoth:
                {
                    // the light meets the entrance retarder, then the polarizer, then the exit retarder: M = Rout·P·Rin
                    var pol = ElementMath.AtAzimuth(ElementMath.IdealPolarizer(), th);
                    var rin = ElementMath.AtAzimuth(ElementMath.Retarder(V(InRetKey, lambdaNm, led, 0), 0, 1), th + V(InOffsetKey, lambdaNm, led, 45));
                    var rout = ElementMath.AtAzimuth(ElementMath.Retarder(V(OutRetKey, lambdaNm, led, 0), 0, 1), th + V(OutOffsetKey, lambdaNm, led, 45));
                    m = ElementMath.Mul(rout, ElementMath.Mul(pol, rin));
                    break;
                }
                default:
                {
                    var pol = ElementMath.AtAzimuth(ElementMath.IdealPolarizer(), th);
                    var ret = ElementMath.AtAzimuth(ElementMath.Retarder(V(PlateRetKey, lambdaNm, led, 0), 0, 1), th + V(PlateOffsetKey, lambdaNm, led, 0));
                    m = Concept == PolarizerConcept.RetarderBefore ? ElementMath.Mul(pol, ret) : ElementMath.Mul(ret, pol);
                    break;
                }
            }
        }
        return ElementMath.Normalized(m);
    }

    /// <summary>Diattenuation |D| = √(m12² + m13² + m14²) of the normalized matrix at a wavelength.</summary>
    public double Diattenuation(double lambdaNm, int led = -1)
    {
        var m = Matrix(lambdaNm, led);
        return Math.Sqrt(m[0, 1] * m[0, 1] + m[0, 2] * m[0, 2] + m[0, 3] * m[0, 3]);
    }

    /// <summary>Extinction ratio Tmax/Tmin = (1 + D)/(1 − D) at a wavelength (∞ for an ideal polarizer, |D| within
    /// <see cref="IdealD"/> of 1: rounding alone gives 1 − |D| of about 1e-16 there).</summary>
    public double ExtinctionRatio(double lambdaNm, int led = -1)
    {
        double d = Diattenuation(lambdaNm, led);
        return d >= 1 - IdealD ? double.PositiveInfinity : (1 + d) / (1 - d);
    }

    /// <summary>|D| this close to 1 is an ideal polarizer's (<see cref="ExtinctionRatio"/> ∞).</summary>
    public const double IdealD = 1e-12;

    /// <summary>Every parameter of the active terms (what the editor shows and a fit may vary).</summary>
    public IEnumerable<(ElementTerm Term, Parameter P)> ActiveParameters() =>
        ActiveTerms.SelectMany(t => t.Active().Select(p => (t, p)));

    public ElementModel Clone()
    {
        var c = (ElementModel)MemberwiseClone();
        c.Terms = Terms.Select(t => t.Clone()).ToList();
        c.LedWavelengths = LedWavelengths.ToArray();
        return c;
    }
}

/// <summary>Mueller algebra of the element models (4×4, row-major [row, col]).</summary>
public static class ElementMath
{
    private const double Rad = Math.PI / 180;

    /// <summary>R(θ) = [[1, 0, 0, 0], [0, cos2θ, sin2θ, 0], [0, −sin2θ, cos2θ, 0], [0, 0, 0, 1]] (θ in degrees).</summary>
    public static double[,] Rotation(double thetaDeg)
    {
        double c = Math.Cos(2 * thetaDeg * Rad), s = Math.Sin(2 * thetaDeg * Rad);
        return new double[,] { { 1, 0, 0, 0 }, { 0, c, s, 0 }, { 0, -s, c, 0 }, { 0, 0, 0, 1 } };
    }

    /// <summary>A rotator: the polarization's azimuth turns by +ρ (R(−ρ)).</summary>
    public static double[,] Rotator(double rhoDeg) => Rotation(-rhoDeg);

    /// <summary>The element <paramref name="m0"/> (defined with its axis on x) at azimuth θ: R(−θ)·M0·R(θ).</summary>
    public static double[,] AtAzimuth(double[,] m0, double thetaDeg) => Mul(Rotation(-thetaDeg), Mul(m0, Rotation(thetaDeg)));

    /// <summary>A linear retarder with its fast axis on x, retardance δ (degrees), diattenuation D along the axes (m12 = D)
    /// and the retarding block scaled by P (with √(1 − D²), a non-depolarizing diattenuating retarder at P = 1).</summary>
    public static double[,] Retarder(double deltaDeg, double d, double p)
    {
        double k = p * Math.Sqrt(Math.Max(0, 1 - d * d));
        double c = k * Math.Cos(deltaDeg * Rad), s = k * Math.Sin(deltaDeg * Rad);
        return new double[,] { { 1, d, 0, 0 }, { d, 1, 0, 0 }, { 0, 0, c, s }, { 0, 0, -s, c } };
    }

    /// <summary>The ideal polarizer on x, normalized (m11 = 1).</summary>
    public static double[,] IdealPolarizer() => new double[,] { { 1, 1, 0, 0 }, { 1, 1, 0, 0 }, { 0, 0, 0, 0 }, { 0, 0, 0, 0 } };

    /// <summary>Kleim's imperfect polarizer on x, exact: it passes the input state of ellipticity angle γin and emits the state
    /// of ellipticity angle γout (degrees), M = s_out·s_inᵀ with s = (1, cos 2γ, 0, sin 2γ) (normalized; the Mueller matrix of
    /// the Jones projector |e_out⟩⟨e_in|, so physical for any γ). To first order m14 = m24 = 2γin, m41 = m42 = 2γout with γ in
    /// radians (Kleim's eq. 44).</summary>
    public static double[,] EllipticalPolarizer(double gammaInDeg, double gammaOutDeg)
    {
        double[] sIn = { 1, Math.Cos(2 * gammaInDeg * Rad), 0, Math.Sin(2 * gammaInDeg * Rad) };
        double[] sOut = { 1, Math.Cos(2 * gammaOutDeg * Rad), 0, Math.Sin(2 * gammaOutDeg * Rad) };
        var m = new double[4, 4];
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) m[i, j] = sOut[i] * sIn[j];
        return m;
    }

    /// <summary>Kleim's polarizer with the leaky polarizer's leak: the pass channel |e_out⟩⟨e_in| plus, incoherently, ε of it through
    /// the orthogonal states, M = (s_out·s_inᵀ + ε·s̄_out·s̄_inᵀ)/(1 + ε) with s = (1, cos 2γ, 0, sin 2γ) and s̄ = (1, −cos 2γ, 0,
    /// −sin 2γ) (γ in degrees). A sum of two pure systems, so physical; |D| = (1 − ε)/(1 + ε). ε = 0 is
    /// <see cref="EllipticalPolarizer"/>, γ = 0 is <see cref="LeakyPolarizer"/>.</summary>
    public static double[,] LeakyEllipticalPolarizer(double gammaInDeg, double gammaOutDeg, double leak)
    {
        double ci = Math.Cos(2 * gammaInDeg * Rad), si = Math.Sin(2 * gammaInDeg * Rad);
        double co = Math.Cos(2 * gammaOutDeg * Rad), so = Math.Sin(2 * gammaOutDeg * Rad);
        double[] sIn = { 1, ci, 0, si }, bIn = { 1, -ci, 0, -si };
        double[] sOut = { 1, co, 0, so }, bOut = { 1, -co, 0, -so };
        double n = 1 + leak;
        var m = new double[4, 4];
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) m[i, j] = (sOut[i] * sIn[j] + leak * bOut[i] * bIn[j]) / n;
        return m;
    }

    /// <summary>Kleim's polarizer with a partly coherent leak (angles in degrees): Jones U_out·diag(1, a)·U_in plus, incoherently, ε
    /// through the orthogonal states, where the face retarders U (45°, retardance 2γ) turn x into the elliptical pass states
    /// s = (1, cos 2γ, 0, sin 2γ). In Mueller terms M = R_out·(H(a) + ε·P_y)·R_in, normalized, with H(a) the Mueller matrix of
    /// Jones diag(1, a) (Hauge's complex leakage) and P_y the y polarizer. A sum of two pure systems, so physical. a = 0 is
    /// <see cref="LeakyEllipticalPolarizer"/>; γ = 0 and ε = 0 give m33 = m44 = 2a′/(1 + |a|²), m34 = −m43 = 2a″/(1 + |a|²).</summary>
    public static double[,] KleimPolarizer(double gammaInDeg, double gammaOutDeg, double leak, double coherentRe, double coherentIm)
    {
        double aa = coherentRe * coherentRe + coherentIm * coherentIm, n = 1 + aa;
        var core = new double[,]
        {
            { n + leak, 1 - aa - leak, 0, 0 },
            { 1 - aa - leak, n + leak, 0, 0 },
            { 0, 0, 2 * coherentRe, 2 * coherentIm },
            { 0, 0, -2 * coherentIm, 2 * coherentRe },
        };
        // the exit retarder makes x into s_out; the entrance one (the opposite retardance) makes s_in into x
        var rOut = AtAzimuth(Retarder(2 * gammaOutDeg, 0, 1), 45);
        var rIn = AtAzimuth(Retarder(-2 * gammaInDeg, 0, 1), 45);
        return Normalized(Mul(rOut, Mul(core, rIn)));
    }

    /// <summary>The incoherently leaky polarizer: the blocked axis passes ε of the intensity with no phase relation.</summary>
    public static double[,] LeakyPolarizer(double eps)
    {
        double a = (1 - eps) / (1 + eps);
        return new double[,] { { 1, a, 0, 0 }, { a, 1, 0, 0 }, { 0, 0, 0, 0 }, { 0, 0, 0, 0 } };
    }

    /// <summary>The general (coherent) polarizer, px = 1 and py real: (px² + py², px² − py², 2·px·py) normalized.</summary>
    public static double[,] GeneralPolarizer(double py)
    {
        double n = 1 + py * py, a = (1 - py * py) / n, b = 2 * py / n;
        return new double[,] { { 1, a, 0, 0 }, { a, 1, 0, 0 }, { 0, 0, b, 0 }, { 0, 0, 0, b } };
    }

    public static double[,] Mul(double[,] a, double[,] b)
    {
        var c = new double[4, 4];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                double s = 0;
                for (int k = 0; k < 4; k++) s += a[i, k] * b[k, j];
                c[i, j] = s;
            }
        return c;
    }

    /// <summary>The matrix divided by its m11 (unchanged where m11 is 0).</summary>
    public static double[,] Normalized(double[,] m)
    {
        double m11 = m[0, 0];
        if (m11 == 0 || !double.IsFinite(m11)) return m;
        var n = new double[4, 4];
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) n[i, j] = m[i, j] / m11;
        return n;
    }

    /// <summary>Solves the augmented m×(m+1) system by Gauss–Jordan with partial pivoting; null if singular.</summary>
    public static double[] Solve(double[,] a, int m)
    {
        for (int c = 0; c < m; c++)
        {
            int piv = c;
            for (int r = c + 1; r < m; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
            if (Math.Abs(a[piv, c]) < 1e-300) return null;
            if (piv != c) for (int k = 0; k <= m; k++) (a[c, k], a[piv, k]) = (a[piv, k], a[c, k]);
            for (int r = 0; r < m; r++)
            {
                if (r == c) continue;
                double f = a[r, c] / a[c, c];
                if (f == 0) continue;
                for (int k = c; k <= m; k++) a[r, k] -= f * a[c, k];
            }
        }
        var x = new double[m];
        for (int r = 0; r < m; r++) x[r] = a[r, m] / a[r, r];
        return x;
    }
}
