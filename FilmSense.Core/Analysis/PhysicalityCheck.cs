#nullable disable
using System.Numerics;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Physical validity of one material's optical constants (Model Validation, "Physical values"). Three checks:
/// <list type="bullet">
/// <item>P1, negative absorption: ε₂ &lt; 0 (κ = ε₂/(2|N|)) or n &lt; 0 anywhere the data samples the film, LED bands
/// included. An oscillator material is evaluated from the signed sum of its terms: its displayed k hides gain.</item>
/// <item>P2, negative or invalid terms: a strength or width with an unphysical sign, a pole or undamped line inside the
/// sampled spectrum, an EMA fraction outside its range.</item>
/// <item>K, Kramers-Kronig realizability on the measured span: R = ε₁ − 1 − KK_W[ε₂], the transform over the measured
/// window only (nothing assumed outside it). Absorption outside the window adds to R only terms that are
/// non-decreasing in E (C1) with E²·R non-decreasing too (C2); L is the smallest max-norm change of N (ε₂ held fixed,
/// |N| floored at <see cref="ModelReportMath.KkIndexFloor"/>) that removes every pairwise violation.</item>
/// </list>
/// Limits: only C1 and C2 are graded (a first-order necessary test, not sufficiency); tabulated n,k (and graded table
/// hosts) are not K-tested; gain outside the measured range is seen only through P2, or P1 in the LED tails; a term
/// narrower than four grid steps means K is not checked. Pure: no model is changed.
/// </summary>
internal static class PhysicalityCheck
{
    internal const double Hc = 1239.84193;

    /// <summary>Photon-energy span (eV): measured EMin..EMax, and the sampled SMin..SMax (LED quadrature included).</summary>
    internal readonly record struct Span(double EMin, double EMax, double SMin, double SMax);

    /// <summary>The span of a dataset: its wavelengths, extended to every LED quadrature wavelength when the model
    /// integrates over the LED bands.</summary>
    internal static Span SpanOf(double[] wavelengthsNm, IReadOnlyList<LedLineshape> leds, bool ledCorrection)
    {
        double wMin = wavelengthsNm.Min(), wMax = wavelengthsNm.Max();
        double sMin = wMin, sMax = wMax;
        if (ledCorrection && leds != null && leds.Count == wavelengthsNm.Length)
            foreach (var ls in leds)
            {
                if (ls == null || !(ls.W > 0)) continue;
                try
                {
                    var (q, _) = ls.GenerateQuadrature(Services.AnalysisSettings.Current.LedQuadrature);
                    foreach (double x in q)
                        if (double.IsFinite(x) && x > 0) { sMin = Math.Min(sMin, x); sMax = Math.Max(sMax, x); }
                }
                catch
                {
                    // a malformed LED shape: its band is left out of the sampled span
                }
            }

        return new Span(Hc / wMax, Hc / wMin, Hc / sMax, Hc / sMin);
    }

    internal static Span Union(IEnumerable<Span> spans)
    {
        var list = spans.ToList();
        return new Span(list.Min(s => s.EMin), list.Max(s => s.EMax), list.Min(s => s.SMin), list.Max(s => s.SMax));
    }

    // ---- evaluation ------------------------------------------------------------------------------------------------

    /// <summary>ε on a uniform energy grid whose measured nodes J0..J1 run exactly from EMin to EMax and whose ends
    /// reach the sampled span. ε₂ keeps its sign; ReN is the real index (oscillators: of the principal root).</summary>
    internal sealed class Evaluation
    {
        public double[] E, Eps1, Eps2, AbsN, ReN;
        public int J0, J1;
        public double Step, Width, Slope0, Slope1;
        public bool Resolved, Finite, FromOscillatorTerms;
    }

    /// <summary>(ε₁, ε₂ signed) of an oscillator material at photon energy <paramref name="eHc"/> (eV, Hc scale), from
    /// its terms on the model's own 1240 energy scale. A Tauc-Lorentz term within <see cref="ModelReportMath.TlGapGuardEv"/>
    /// of its Eg takes the line between its values at Eg ∓ guard: its closed form loses its finite part at E = Eg.</summary>
    internal static (double Eps1, double Eps2) OscillatorEpsilon(OscillatorModel om, double eHc)
    {
        double e = eHc * 1240.0 / Hc;
        double eps1 = om.Params.Background.DeltaEps1(e), eps2 = 0;
        foreach (var o in om.Params.Oscillators)
        {
            if (!o.Enabled) continue;
            double d1, d2;
            if (o is TaucLorentzOscillator tl && tl.Eg.Value > 0 && Math.Abs(e - tl.Eg.Value) < ModelReportMath.TlGapGuardEv)
            {
                double g = tl.Eg.Value, guard = ModelReportMath.TlGapGuardEv;
                var (a1, a2) = o.EvaluateEpsilon(g - guard);
                var (b1, b2) = o.EvaluateEpsilon(g + guard);
                double t = (e - (g - guard)) / (2 * guard);
                d1 = a1 + t * (b1 - a1);
                d2 = a2 + t * (b2 - a2);
            }
            else
            {
                (d1, d2) = o.EvaluateEpsilon(e);
            }

            eps1 += d1;
            eps2 += d2;
        }

        return (eps1, eps2);
    }

    /// <summary>The narrowest spectral feature (eV) the grid must resolve.</summary>
    internal static double NarrowestWidth(IMaterialModel material, Span span)
    {
        switch (material)
        {
            case OscillatorModel om:
            {
                double w = double.PositiveInfinity;
                foreach (var o in om.Params.Oscillators)
                {
                    if (!o.Enabled) continue;
                    (double br, double en) = o switch
                    {
                        LorentzOscillator x => (x.Br.Value, x.En.Value),
                        GaussianOscillator x => (x.Br.Value, x.En.Value),
                        TaucLorentzOscillator x => (x.Br.Value, x.En.Value),
                        _ => (double.NaN, double.NaN),   // Drude: its sharp part sits at 0 eV
                    };
                    if (!(br > 0)) continue;
                    double c = Math.Abs(en) * Hc / 1240.0;
                    if (c >= span.SMin - 1 && c <= span.SMax + 1) w = Math.Min(w, br);
                }

                return w;
            }
            case CauchyModel c when c.Params.kAmp.Value != 0 && c.Params.Exp.Value > 0:
                return 1.0 / c.Params.Exp.Value;
            case CauchyFsModel f when f.Params.K633.Value != 0 && f.Params.Kslope.Value > 0:
                return 1.959 / f.Params.Kslope.Value;
            case BSplineModel b when b.Params.NodeEnergies is { Length: > 1 } ne:
                return 1.5 * Enumerable.Range(1, ne.Length - 1).Min(i => Math.Abs(ne[i] - ne[i - 1]));
            case GradedModel g:
                return NarrowestWidth(g.Inner, span);
            case UniaxialModel u:
                return NarrowestWidth(u.MaterialXY, span);
            default:
                return double.PositiveInfinity;
        }
    }

    /// <summary>
    /// Evaluates a material over the span. <paramref name="scale"/>: a graded slice's factor s (ε → s²ε).
    /// <paramref name="extraordinaryOf"/>: evaluate that uniaxial film's extraordinary (difference-mode) index instead.
    /// </summary>
    internal static Evaluation Evaluate(IMaterialModel material, Span span, double scale = 1.0, UniaxialModel extraordinaryOf = null)
    {
        var host = material is GradedModel gm ? gm.Inner : material;
        double w = extraordinaryOf != null ? NarrowestWidth(extraordinaryOf.MaterialXY, span) : NarrowestWidth(host, span);
        double h0 = Math.Clamp(w / ModelReportMath.KkStepsPerWidth, ModelReportMath.KkMinStepEv, ModelReportMath.KkStepEv);
        int nIn = Math.Clamp((int)Math.Ceiling((span.EMax - span.EMin) / h0), ModelReportMath.KkMinNodes, ModelReportMath.KkMaxNodes);
        double h = (span.EMax - span.EMin) / nIn;
        int lo = Math.Max(0, (int)Math.Ceiling((span.EMin - span.SMin) / h - 1e-9));
        int hi = Math.Max(0, (int)Math.Ceiling((span.SMax - span.EMax) / h - 1e-9));
        int n = lo + nIn + hi + 1;
        var grid = new double[n];
        for (int j = 0; j < n; j++) grid[j] = span.EMin + (j - lo) * h;

        // + 4 probes for the ε₂ slopes at the measured edges
        double dlt = h / 4;
        var all = grid.Concat(new[] { span.EMin - dlt, span.EMin + dlt, span.EMax - dlt, span.EMax + dlt }).ToArray();
        int m = all.Length;
        var e1 = new double[m];
        var e2 = new double[m];
        var absN = new double[m];
        var reN = new double[m];
        bool fromTerms = host is OscillatorModel && extraordinaryOf == null;
        if (fromTerms)
        {
            var om = (OscillatorModel)host;
            for (int j = 0; j < m; j++)
            {
                var (a, b) = OscillatorEpsilon(om, all[j]);
                e1[j] = a;
                e2[j] = b;
                double mod = Math.Sqrt(a * a + b * b);
                absN[j] = Math.Sqrt(mod);
                reN[j] = Math.Sqrt(Math.Max(0, (mod + a) / 2));   // principal root: n ≥ 0 (not judged for oscillators)
            }
        }
        else
        {
            var wl = all.Select(x => Hc / x).ToArray();
            Complex[] nAll;
            if (extraordinaryOf != null)
            {
                Complex[] nXy;
                if (extraordinaryOf.MaterialXY is OscillatorModel oxy)
                {
                    // the forward model's branch of an oscillator: the principal √ε, conjugated to k ≥ 0
                    nXy = new Complex[m];
                    for (int j = 0; j < m; j++)
                    {
                        var (a, b) = OscillatorEpsilon(oxy, all[j]);
                        var r = Complex.Sqrt(new Complex(a, -b));
                        nXy[j] = r.Imaginary > 0 ? Complex.Conjugate(r) : r;
                    }
                }
                else
                {
                    nXy = extraordinaryOf.MaterialXY.CalculateOpticalConstants(wl).N;
                }

                double dA = extraordinaryOf.DiffA.Value, dB = extraordinaryOf.DiffB.Value, dC = extraordinaryOf.DiffC.Value;
                nAll = new Complex[m];
                for (int j = 0; j < m; j++)
                {
                    double um2 = wl[j] / 1000.0 * (wl[j] / 1000.0);
                    nAll[j] = new Complex(nXy[j].Real + dA + dB / um2 + dC / (um2 * um2), nXy[j].Imaginary);
                }
            }
            else
            {
                nAll = host.CalculateOpticalConstants(wl).N;
            }

            for (int j = 0; j < m; j++)
            {
                var eps = nAll[j] * nAll[j];
                e1[j] = eps.Real;
                e2[j] = -eps.Imaginary;
                absN[j] = Complex.Abs(nAll[j]);
                reN[j] = nAll[j].Real;
            }
        }

        if (scale != 1.0)
        {
            double s2 = scale * scale;
            for (int j = 0; j < m; j++) { e1[j] *= s2; e2[j] *= s2; absN[j] *= scale; reN[j] *= scale; }
        }

        var ev = new Evaluation
        {
            E = grid, Eps1 = e1[..n], Eps2 = e2[..n], AbsN = absN[..n], ReN = reN[..n], J0 = lo, J1 = lo + nIn, Step = h, Width = w,
            Resolved = !(h > w / 4), FromOscillatorTerms = fromTerms,
            Slope0 = (e2[n + 1] - e2[n]) / (2 * dlt), Slope1 = (e2[n + 3] - e2[n + 2]) / (2 * dlt),
        };
        ev.Finite = double.IsFinite(ev.Slope0) && double.IsFinite(ev.Slope1);
        for (int j = ev.J0; j <= ev.J1 && ev.Finite; j++)
            if (!double.IsFinite(ev.Eps1[j]) || !double.IsFinite(ev.Eps2[j])) ev.Finite = false;
        return ev;
    }

    // ---- P2: negative or invalid terms -----------------------------------------------------------------------------

    internal enum TermKind { Gain, NonCausal, Domain }

    /// <summary>A negative or invalid term. Label: "Amp2 &lt; 0" (1-based, as the Results panel numbers oscillators);
    /// ParamKey: the offending parameter's fit key; StrengthKey: the parameter a fix switches off (null: none).</summary>
    internal sealed record NegativeTerm(TermKind Kind, string Label, string ParamKey, string StrengthKey, int Oscillator,
        double Significance, double PositionEv = double.NaN);

    /// <summary>The enabled terms of <paramref name="material"/> with an unphysical sign or position (§ the class
    /// summary). Significance: the largest |Δε_term|/(2·max(|N|, floor)) over the measured nodes (kAmp/k633: max |k|);
    /// Domain errors are infinitely significant.</summary>
    internal static List<NegativeTerm> NegativeTerms(IMaterialModel material, Evaluation ev, Span span, int layer, string keyPrefix)
    {
        var list = new List<NegativeTerm>();
        string pre = keyPrefix ?? "";
        string Key(string k) => $"{pre}{k}.Layer{layer}";
        string OscKey(string p, int o) => $"{pre}{p}.Osc{o}.Layer{layer}";
        double Sig(Func<double, (double, double)> term)
        {
            double s = 0;
            for (int j = ev.J0; j <= ev.J1; j++)
            {
                var (d1, d2) = term(ev.E[j] * 1240.0 / Hc);
                double v = Math.Sqrt(d1 * d1 + d2 * d2) / (2 * Math.Max(ev.AbsN[j], ModelReportMath.KkIndexFloor));
                if (double.IsFinite(v)) s = Math.Max(s, v);
            }
            return s;
        }
        bool InSpan(double enModel) { double c = Math.Abs(enModel) * Hc / 1240.0; return c >= span.SMin && c <= span.SMax; }
        double MaxAbsK(IMaterialModel mat)
        {
            double s = 0;
            var wl = Enumerable.Range(ev.J0, ev.J1 - ev.J0 + 1).Select(j => Hc / ev.E[j]).ToArray();
            foreach (double k in mat.CalculateOpticalConstants(wl).k) if (double.IsFinite(k)) s = Math.Max(s, Math.Abs(k));
            return s;
        }

        switch (material)
        {
            case OscillatorModel om:
            {
                var bg = om.Params.Background;
                if (bg.UVAmp.Value < 0)
                    list.Add(new(TermKind.Gain, $"{pre}UVAmp < 0", Key("UVAmp"), Key("UVAmp"), -1,
                        Sig(e => (bg.UVAmp.Value / (bg.UVEn.Value * bg.UVEn.Value - e * e), 0))));
                if (bg.IRAmp.Value < 0)
                    list.Add(new(TermKind.Gain, $"{pre}IRAmp < 0", Key("IRAmp"), Key("IRAmp"), -1,
                        Sig(e => (bg.IRAmp.Value / (1e-6 - e * e), 0))));
                if (bg.UVAmp.Value != 0 && InSpan(bg.UVEn.Value))
                    list.Add(new(TermKind.Domain, $"{pre}UV pole at {Math.Abs(bg.UVEn.Value):0.00} eV", Key("UVEn"), Key("UVAmp"), -1,
                        double.PositiveInfinity, Math.Abs(bg.UVEn.Value)));
                for (int o = 0; o < om.Params.Oscillators.Count; o++)
                {
                    var osc = om.Params.Oscillators[o];
                    if (!osc.Enabled) continue;
                    int oi = o;
                    string N(string p) => $"{pre}{p}{oi + 1}";
                    double S() => Sig(e => osc.EvaluateEpsilon(e));
                    switch (osc)
                    {
                        case LorentzOscillator lz:
                            if (lz.Br.Value < 0 && lz.Amp.Value != 0)
                                list.Add(new(TermKind.NonCausal, N("Br") + " < 0", OscKey("Br", o), OscKey("Amp", o), o, S()));
                            else if (lz.Amp.Value < 0 && lz.Br.Value > 0)
                                list.Add(new(TermKind.Gain, N("Amp") + " < 0", OscKey("Amp", o), OscKey("Amp", o), o, S()));
                            else if (lz.Br.Value == 0 && lz.Amp.Value != 0 && InSpan(lz.En.Value))
                                list.Add(new(TermKind.Domain, $"{N("Br")} = 0 at {Math.Abs(lz.En.Value):0.00} eV", OscKey("Br", o), OscKey("Amp", o), o,
                                    double.PositiveInfinity, Math.Abs(lz.En.Value)));
                            break;
                        case GaussianOscillator ga:
                            if (ga.Br.Value > 0 && ga.Amp.Value * ga.En.Value < 0)
                            {
                                string bad = ga.Amp.Value < 0 ? "Amp" : "En";
                                list.Add(new(TermKind.Gain, N(bad) + " < 0", OscKey(bad, o), OscKey("Amp", o), o, S()));
                            }
                            break;
                        case TaucLorentzOscillator tl:
                            if (tl.Eg.Value < 0)
                                list.Add(new(TermKind.Domain, N("Eg") + " < 0", OscKey("Eg", o), OscKey("Amp", o), o, double.PositiveInfinity));
                            else if (tl.Br.Value < 0 && tl.Amp.Value * tl.En.Value != 0)
                                list.Add(new(TermKind.NonCausal, N("Br") + " < 0", OscKey("Br", o), OscKey("Amp", o), o, S()));
                            else if (tl.Br.Value > 0 && tl.Amp.Value * tl.En.Value < 0)
                            {
                                string bad = tl.Amp.Value < 0 ? "Amp" : "En";
                                list.Add(new(TermKind.Gain, N(bad) + " < 0", OscKey(bad, o), OscKey("Amp", o), o, S()));
                            }
                            break;
                    }
                }

                break;
            }
            case CauchyModel c when c.Params.kAmp.Value < 0:
                list.Add(new(TermKind.Gain, $"{pre}kAmp < 0", Key("kAmp"), Key("kAmp"), -1, MaxAbsK(c)));
                break;
            case CauchyFsModel f when f.Params.K633.Value < 0:
                list.Add(new(TermKind.Gain, $"{pre}k633 < 0", Key("k633"), Key("k633"), -1, MaxAbsK(f)));
                break;
        }

        return list;
    }

    // ---- K: Kramers-Kronig realizability ----------------------------------------------------------------------------

    internal enum KkPath { Analytic, Transparent, Numeric, Skipped }
    internal enum KkCause { None, FallsTransparent, FallsAbsorbing, BelowOneTransparent, TooLowForAbsorption }

    /// <summary>L1/L2: the C1/C2 bounds (index units); ShortNm–LongNm: the argmax pair of the dominant condition.</summary>
    internal sealed record KkResult(KkPath Path, double L1, double L2, double ShortNm, double LongNm, KkCause Cause, string SkipReason = null)
    {
        public double L => Math.Max(L1, L2);
    }

    /// <summary>Exactly Kramers-Kronig consistent without any evaluation: an oscillator material with no negative or
    /// invalid term whose enabled terms are all exact KK pairs and s²·Einf ≥ 1 (Einf − 1, out-of-range absorption and
    /// outside poles all satisfy C1 and C2), or a Kramers-Kronig B-spline covering the measured span with s²·EpsInf ≥ 1.</summary>
    internal static bool AnalyticallyConsistent(IMaterialModel material, double scale, Span span, bool anyTerm)
    {
        if (anyTerm) return false;
        switch (material)
        {
            case OscillatorModel om:
            {
                var bg = om.Params.Background;
                if (scale * scale * bg.Einf.Value < 1 || bg.UVAmp.Value < 0 || bg.IRAmp.Value < 0) return false;
                return om.Params.Oscillators.Where(o => o.Enabled)
                    .All(o => o is GaussianOscillator or LorentzOscillator or TaucLorentzOscillator or DrudeOscillator or CodyLorentzOscillator);
            }
            case BSplineModel b when b.Params.KkConsistent && b.Params.NodeEnergies is { Length: > 1 } ne:
                return scale * scale * b.Params.EpsInf.Value >= 1
                       && ne.Min() <= span.EMin - ModelReportMath.KkNodeCoverEv && ne.Max() >= span.EMax + ModelReportMath.KkNodeCoverEv;
            default:
                return false;
        }
    }

    /// <summary>K on the measured nodes of an evaluation (numeric, or the transparent shortcut).</summary>
    internal static KkResult Kramers(Evaluation ev)
    {
        int n0 = ev.J0, n1 = ev.J1, m = n1 - n0 + 1;
        var e = new double[m];
        var e1 = new double[m];
        var e2 = new double[m];
        var absN = new double[m];
        for (int i = 0; i < m; i++) { e[i] = ev.E[n0 + i]; e1[i] = ev.Eps1[n0 + i]; e2[i] = ev.Eps2[n0 + i]; absN[i] = ev.AbsN[n0 + i]; }
        var r = new double[m];
        bool transparent = e2.All(x => x == 0);
        int from = 0, to = m - 1;
        if (transparent)
        {
            for (int i = 0; i < m; i++) r[i] = e1[i] - 1;
        }
        else
        {
            // the edge values and slopes go into closed-form cubic edge pieces; the remainder (zero with zero slope at
            // both ends) through the numeric transform. Edge nodes carry the exact log singularity: excluded.
            double a = e[0], b = e[m - 1], d = Math.Min(ModelReportMath.KkEdgePieceEv, (b - a) / 4);
            var rem = new double[m];
            for (int i = 0; i < m; i++)
                rem[i] = e2[i] - EdgePiece(e2[0], ev.Slope0, a, d, false, e[i]) - EdgePiece(e2[m - 1], ev.Slope1, b, d, true, e[i]);
            rem[0] = rem[m - 1] = 0;
            var kk = KramersKronig.Eps1FromEps2(e, rem);
            for (int i = 1; i < m - 1; i++)
                r[i] = e1[i] - 1 - kk[i] - EdgePieceKk(e2[0], ev.Slope0, a, d, false, e[i]) - EdgePieceKk(e2[m - 1], ev.Slope1, b, d, true, e[i]);
            from = 1;
            to = m - 2;
        }

        int len = to - from + 1;
        var (l1, a1, b1, l2, a2, b2) = Bounds(e.AsSpan(from, len), r.AsSpan(from, len), absN.AsSpan(from, len));
        bool c1 = l1 >= l2;
        int pa = (c1 ? a1 : a2), pb = (c1 ? b1 : b2);
        double shortNm = double.NaN, longNm = double.NaN;
        var cause = KkCause.None;
        if (pa >= 0 && pb >= 0)
        {
            int ia = from + pa, ib = from + pb;   // ia: lower energy (longer wavelength)
            shortNm = Hc / e[ib];
            longNm = Hc / e[ia];
            double ka = e2[ia] / (2 * Math.Max(absN[ia], 1e-12)), kb = e2[ib] / (2 * Math.Max(absN[ib], 1e-12));
            bool clear = ka < ModelReportMath.TransparentKappa && kb < ModelReportMath.TransparentKappa;
            double na = ev.ReN[n0 + ia], nb = ev.ReN[n0 + ib];
            cause = c1 ? (clear ? KkCause.FallsTransparent : KkCause.FallsAbsorbing)
                : clear && (na < 1 || nb < 1) ? KkCause.BelowOneTransparent : KkCause.TooLowForAbsorption;
        }

        return new KkResult(transparent ? KkPath.Transparent : KkPath.Numeric, l1, l2, shortNm, longNm, cause);
    }

    /// <summary>
    /// The exact pairwise bound: over node pairs a &lt; b (Ea &lt; Eb), the smallest max |δN| (ε₂ fixed, |δε₁| ≤ t(2|N| + t),
    /// |N| floored) that removes a C1 violation R_a &gt; R_b, and the same for C2 on E²R. Returns each bound with its
    /// argmax pair (indices into the spans).
    /// </summary>
    internal static (double L1, int A1, int B1, double L2, int A2, int B2) Bounds(ReadOnlySpan<double> e, ReadOnlySpan<double> r,
        ReadOnlySpan<double> absN)
    {
        double l1 = 0, l2 = 0;
        int a1 = -1, b1 = -1, a2 = -1, b2 = -1;
        for (int a = 0; a < e.Length; a++)
        {
            double wa = Math.Max(absN[a], ModelReportMath.KkIndexFloor), sa = e[a] * e[a];
            for (int b = a + 1; b < e.Length; b++)
            {
                double wb = Math.Max(absN[b], ModelReportMath.KkIndexFloor), sb = e[b] * e[b];
                double v1 = r[a] - r[b], s = wa + wb;                                   // C1
                if (v1 > 2 * s * l1)                                                     // the linearized v/(2s) bounds t from above
                {
                    double t = (Math.Sqrt(s * s + 2 * v1) - s) / 2;
                    if (t > l1) { l1 = t; a1 = a; b1 = b; }
                }

                double v2 = sa * r[a] - sb * r[b], q = sa * wa + sb * wb, p = sa + sb;  // C2
                if (v2 > 2 * q * l2)
                {
                    double t = (Math.Sqrt(q * q + p * v2) - q) / p;
                    if (t > l2) { l2 = t; a2 = a; b2 = b; }
                }
            }
        }

        return (l1, a1, b1, l2, a2, b2);
    }

    // q(x) = (f + g x)(1 − x/D)², x = distance into the range (0..D), g = ±slope + 2f/D (− at the upper edge): q and q'
    // match ε₂ at the edge; q = q' = 0 at x = D.
    private static double[] EdgeCoeffs(double f, double slope, double d, bool upper)
    {
        double g = (upper ? -slope : slope) + 2 * f / d;
        return new[] { f, g - 2 * f / d, f / (d * d) - 2 * g / d, g / (d * d) };
    }

    internal static double EdgePiece(double f, double slope, double edge, double d, bool upper, double e)
    {
        double x = upper ? edge - e : e - edge;
        if (x < 0 || x > d) return 0;
        var c = EdgeCoeffs(f, slope, d, upper);
        return c[0] + x * (c[1] + x * (c[2] + x * c[3]));
    }

    /// <summary>The edge piece's contribution to KK[ε₂] at E: (1/π)[P∫q/(E′−E) + ∫q/(E′+E)] in closed form.</summary>
    internal static double EdgePieceKk(double f, double slope, double edge, double d, bool upper, double e)
    {
        var c = EdgeCoeffs(f, slope, d, upper);
        return upper
            ? -(Pv(c, d, edge - e) + Pv(c, d, edge + e)) / Math.PI
            : (Pv(c, d, e - edge) + Pv(c, d, -e - edge)) / Math.PI;
    }

    // P∫_0^d Σ c_k x^k / (x − u) dx
    private static double Pv(double[] c, double d, double u)
    {
        double p = c[0] + u * (c[1] + u * (c[2] + u * c[3]));
        double s = c[1] * d + c[2] * (u * d + d * d / 2) + c[3] * (u * u * d + u * d * d / 2 + d * d * d / 3);
        return p * Math.Log(Math.Abs((d - u) / u)) + s;
    }

    // ---- one item ----------------------------------------------------------------------------------------------------

    /// <summary>One material's verdict: P1 (κ and n minima with their wavelengths), the P2 terms (and whether any
    /// counts), and K.</summary>
    internal sealed record Verdict(double KappaMin, double KappaNm, double NMin, double NMinNm, bool NegativeAbsorption,
        IReadOnlyList<NegativeTerm> Terms, bool TermsCount, KkResult Kk, Evaluation Ev);

    /// <summary>
    /// Evaluate → P1 → P2 → K for one material (order: counted P2 terms skip K; else a P1 failure; else K).
    /// <paramref name="tabulated"/>: input data — P1 only, at the table limit. <paramref name="scale"/>: a graded
    /// slice's factor. <paramref name="extraordinaryOf"/>: a difference-mode uniaxial film's extraordinary index.
    /// </summary>
    internal static Verdict Assess(IMaterialModel material, Span span, int layer, string keyPrefix, double scale = 1.0,
        bool tabulated = false, UniaxialModel extraordinaryOf = null)
    {
        var host = material is GradedModel gm ? gm.Inner : material;
        var ev = Evaluate(material, span, scale, extraordinaryOf);
        double kMin = double.PositiveInfinity, kNm = double.NaN, nMin = double.PositiveInfinity, nNm = double.NaN;
        for (int j = 0; j < ev.E.Length; j++)
        {
            double kap = ev.Eps2[j] / (2 * ev.AbsN[j]);
            if (double.IsFinite(kap) && kap < kMin) { kMin = kap; kNm = Hc / ev.E[j]; }
            if (!ev.FromOscillatorTerms && double.IsFinite(ev.ReN[j]) && ev.ReN[j] < nMin) { nMin = ev.ReN[j]; nNm = Hc / ev.E[j]; }
        }

        double kLimit = tabulated ? ModelReportMath.TableNegativeKFail : ModelReportMath.NegativeKFail;
        bool p1 = kMin < -kLimit || nMin < -ModelReportMath.NegativeNFail;
        var terms = extraordinaryOf == null && !tabulated ? NegativeTerms(host, ev, span, layer, keyPrefix) : new List<NegativeTerm>();
        bool count = terms.Any(t => t.Kind == TermKind.Domain || t.Significance > ModelReportMath.NegativeTermIndex
                                    || (p1 && t.Kind == TermKind.Gain));
        KkResult kk;
        if (tabulated) kk = new KkResult(KkPath.Skipped, 0, 0, double.NaN, double.NaN, KkCause.None, "table");
        else if (count) kk = new KkResult(KkPath.Skipped, 0, 0, double.NaN, double.NaN, KkCause.None, "negative term");
        else if (extraordinaryOf == null && AnalyticallyConsistent(host, scale, span, terms.Count > 0))
            kk = new KkResult(KkPath.Analytic, 0, 0, double.NaN, double.NaN, KkCause.None);
        else if (!ev.Finite || !ev.Resolved)
            kk = new KkResult(KkPath.Skipped, 0, 0, double.NaN, double.NaN, KkCause.None, ev.Finite ? "unresolved narrow term" : "undefined values");
        else kk = Kramers(ev);
        return new Verdict(kMin, kNm, nMin, nNm, p1, terms, count, kk, ev);
    }

    /// <summary>An effective medium's index over a grid: the number of non-finite values, the κ minimum (and where)
    /// and the n minimum.</summary>
    internal static (int NonFinite, double KappaMin, double KappaNm, double NMin) MixtureCheck(Complex[] n, double[] eEv)
    {
        int bad = 0;
        double kMin = double.PositiveInfinity, kNm = double.NaN, nMin = double.PositiveInfinity;
        for (int j = 0; j < n.Length; j++)
        {
            var x = n[j];
            if (!double.IsFinite(x.Real) || !double.IsFinite(x.Imaginary)) { bad++; continue; }
            var eps = x * x;
            double abs = Complex.Abs(x), kap = -eps.Imaginary / (2 * Math.Max(abs, 1e-12));
            if (kap < kMin) { kMin = kap; kNm = Hc / eEv[j]; }
            nMin = Math.Min(nMin, x.Real);
        }

        return (bad, kMin, kNm, nMin);
    }
}
