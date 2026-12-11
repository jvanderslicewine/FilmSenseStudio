#nullable disable
using System.Numerics;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Context;
using FilmSenseStudio.Model.Oscillators;
using FilmSenseStudio.Optimization;

namespace FilmSenseStudio.Analysis;

/// <summary>Model Validation: the physical validity of every film's optical constants (see <see cref="PhysicalityCheck"/>).</summary>
public sealed partial class AnalysisSession
{
    /// <summary>
    /// Negative absorption, negative or invalid terms and Kramers-Kronig realizability of the rig's films. A single rig
    /// tests its model over its data's span. A multi-sample rig tests the shared layers once (in the primary model) over
    /// the union of the samples' spans, and the layers with per-sample optics in each sample's model over that sample's
    /// span. Failures are titled "Unphysical: …" (the "Physical values" row caps at D); notes have severity 0.
    /// </summary>
    private void AddPhysicalityFindings(ValidationRig rig, List<ModelFinding> findings)
    {
        var capped = new HashSet<(ModelObject, int)>(new LayerKeyComparer());
        if (!rig.Msa)
        {
            var d = rig.SingleData;
            if (d?.Wavelengths is not { Length: > 0 } || rig.SingleModel == null) return;
            var span = PhysicalityCheck.SpanOf(d.Wavelengths, d.LedLineshapes, rig.SingleModel.LedCorrectionEnabled);
            AssessModel(rig.SingleModel, span, null, null, findings, capped);
            return;
        }

        var subjects = new List<(SampleEntry Sample, PhysicalityCheck.Span Span)>();
        foreach (var s in rig.Samples.Where(x => x?.Model != null))
        {
            var (wl, leds) = s.IsIntensity ? (s.Intensity?.Wavelengths, (IReadOnlyList<LedLineshape>)s.Intensity?.LedLineshapes)
                : (s.Data?.Wavelengths, s.Data?.LedLineshapes);
            if (wl is { Length: > 0 }) subjects.Add((s, PhysicalityCheck.SpanOf(wl, leds, s.Model.LedCorrectionEnabled)));
        }

        if (subjects.Count == 0) return;
        var union = PhysicalityCheck.Union(subjects.Select(x => x.Span));
        AssessModel(rig.Primary, union, null, false, findings, capped);
        bool many = subjects.Count >= 2;
        foreach (var (s, span) in subjects)
            AssessModel(s.Model, span, many ? (string.IsNullOrEmpty(s.Label) ? s.FileName : s.Label) : null, true, findings, capped);
    }

    private sealed class LayerKeyComparer : IEqualityComparer<(ModelObject, int)>
    {
        public bool Equals((ModelObject, int) a, (ModelObject, int) b) => ReferenceEquals(a.Item1, b.Item1) && a.Item2 == b.Item2;
        public int GetHashCode((ModelObject, int) k) => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Item1), k.Item2);
    }

    /// <summary>The tested layers of one model: the front stack (no backside films), not coupled layers or voids, films
    /// with a thickness, and the substrate only when its optics vary. <paramref name="perSampleOnly"/>: null = every
    /// layer; true = only layers with per-sample optics; false = only the others.</summary>
    private void AssessModel(ModelObject m, PhysicalityCheck.Span span, string sample, bool? perSampleOnly,
        List<ModelFinding> findings, HashSet<(ModelObject, int)> capped)
    {
        var meta = Optimize.CollectAllParamsForModel(m);
        var tested = new List<int>();
        for (int li = 0; li < m.Layers.Count; li++)
        {
            var layer = m.Layers[li];
            if (layer?.Material == null || layer.Material is CoupledModel or VoidModel) continue;
            if (layer.IsSubstrate ? !OpticsVary(meta, m, li) : !(layer.Thickness?.Value > 0)) continue;
            if (perSampleOnly is bool only && PerSampleOptics(meta, m, li) != only) continue;
            tested.Add(li);
        }

        foreach (int li in tested)   // substrate first: a roughness layer comes after the film it couples to
            AssessLayer(m, li, span, sample, tested.Count > 1, meta, findings, capped);
    }

    /// <summary>Every item of one layer (§ the material table in <see cref="PhysicalityCheck"/>), with its findings.</summary>
    private void AssessLayer(ModelObject m, int li, PhysicalityCheck.Span span, string sample, bool suffixLayer,
        Dictionary<string, FitParameter> meta, List<ModelFinding> findings, HashSet<(ModelObject, int)> capped)
    {
        var layer = m.Layers[li];
        string name = CleanLayerName(layer.Name);
        string suffix = (suffixLayer ? $" ({name})" : "") + (sample != null ? $" [{sample}]" : "");
        bool opticsFitted = OpticsVary(meta, m, li);
        const string FixedSentence = " This layer's optical constants are fixed: replace the material.";

        void Add(ModelFinding f)
        {
            if (findings.Any(x => x.Title == f.Title && x.Measured == f.Measured)) return;
            findings.Add(f);
            if (f.Severity > 0) capped.Add((m, li));
        }
        void Note(string title, string measured, string detail) =>
            Add(new ModelFinding(ReportCategory.Reliability, 0, $"{title} ({name})", detail, null) { Measured = measured + suffix });
        bool Fitted(string key) => key != null && meta.TryGetValue(key, out var fp) && fp.Ref.Fit && string.IsNullOrEmpty(fp.Ref.CoupledTo);
        string In(string prefix) => string.IsNullOrEmpty(prefix) ? "" : $" in {prefix.TrimEnd('.')}";

        // One material item: P2 terms that count, else P1, else K; notes always. Returns its verdict (null: it threw).
        PhysicalityCheck.Verdict Item(IMaterialModel mat, string prefix, double scale = 1.0, bool tabulated = false,
            UniaxialModel extraordinaryOf = null, string kLabel = "", Func<PhysicalityCheck.KkResult, double> judged = null,
            Func<string> kkFix = null, ReportAction kkAction = null)
        {
            PhysicalityCheck.Verdict v;
            try
            {
                v = PhysicalityCheck.Assess(mat, span, li, prefix, scale, tabulated, extraordinaryOf);
            }
            catch
            {
                return null;   // optical constants unavailable: nothing to judge for this item
            }

            var host = mat is GradedModel gm ? gm.Inner : mat;
            string lam(double nm) => double.IsFinite(nm) ? $"{nm:0}" : "?";
            if (v.TermsCount)
            {
                foreach (var t in v.Terms)
                {
                    bool counts = t.Kind == PhysicalityCheck.TermKind.Domain || t.Significance > ModelReportMath.NegativeTermIndex
                                  || (v.NegativeAbsorption && t.Kind == PhysicalityCheck.TermKind.Gain);
                    if (!counts)
                    {
                        Note("Negligible negative term", t.Label, $"{t.Label} changes the index by under {ModelReportMath.NegativeTermIndex} " +
                             "in the measured range: it can't be told from zero.");
                        continue;
                    }

                    bool fitted = Fitted(t.StrengthKey) || Fitted(t.ParamKey);
                    int o = t.Oscillator + 1;
                    string fold = v.NegativeAbsorption && t.Kind == PhysicalityCheck.TermKind.Gain
                        ? (host is OscillatorModel ? $" (ε₂ < 0 at {lam(v.KappaNm)} nm)" : $" (k < 0 at {lam(v.KappaNm)} nm)") : "";
                    string title, detail;
                    ReportAction action = null;
                    if (t.ParamKey.EndsWith($"UVEn.Layer{li}", StringComparison.Ordinal))
                    {
                        double pos = t.PositionEv * PhysicalityCheck.Hc / 1240.0;
                        double v2 = pos >= (span.SMin + span.SMax) / 2
                            ? Math.Round((span.SMax + ModelReportMath.PoleClearanceEv) * 1240.0 / PhysicalityCheck.Hc, 2)
                            : Math.Max(0.05, Math.Round((span.SMin - ModelReportMath.PoleClearanceEv) * 1240.0 / PhysicalityCheck.Hc, 2));
                        title = $"Unphysical: UV pole inside the spectrum{In(prefix)} ({name})";
                        detail = $"The UV pole sits at {t.PositionEv:0.00} eV, inside the spectrum the data samples: the index is singular there. " +
                                 $"Move it to {v2:0.00} eV and refit.";
                        if (fitted) action = new ReportAction(ReportActionKind.RestorePhysicalValue, t.ParamKey, Value: v2);
                    }
                    else if (t.Oscillator < 0)   // a background pole or an Urbach amplitude
                    {
                        bool k = t.Label.Contains("kAmp") || t.Label.Contains("k633");
                        bool uv = t.Label.Contains("UVAmp");
                        title = k ? $"Unphysical: negative extinction{In(prefix)} ({name})"
                            : $"Unphysical: negative {(uv ? "UV" : "IR")} pole{In(prefix)} ({name})";
                        detail = k ? "The Urbach amplitude is negative, so k < 0: the film would amplify light. Switch the extinction off and refit."
                            : $"The {(uv ? "UV" : "IR")} pole has a negative amplitude: a negative oscillator. Switch it off and refit.";
                        if (fitted) action = new ReportAction(ReportActionKind.RemoveUnphysicalTerm, t.StrengthKey);
                    }
                    else if (t.Kind == PhysicalityCheck.TermKind.NonCausal)
                    {
                        title = $"Unphysical: negative broadening, oscillator {o}{In(prefix)} ({name})";
                        detail = $"Oscillator {o} has a negative broadening: it is not causal (its n and k are not a Kramers-Kronig pair). " +
                                 "Switch it off and refit.";
                        if (fitted) action = new ReportAction(ReportActionKind.RemoveUnphysicalOscillator, t.StrengthKey);
                    }
                    else if (t.Kind == PhysicalityCheck.TermKind.Domain && t.Label.Contains("Eg"))
                    {
                        double pin = Math.Max(0.05, Math.Round(span.EMin - EgBelowSpectrumEv, 2));
                        title = $"Unphysical: negative band gap, oscillator {o}{In(prefix)} ({name})";
                        detail = $"Oscillator {o} has a negative band gap: the Tauc-Lorentz formula is singular at E = |Eg|. Fix Eg just outside the spectrum.";
                        if (fitted) action = new ReportAction(ReportActionKind.PinEgOutsideSpectrum, t.ParamKey, Value: pin);
                    }
                    else if (t.Kind == PhysicalityCheck.TermKind.Domain)   // an undamped line in the spectrum
                    {
                        title = $"Unphysical: undamped oscillator {o} in the spectrum{In(prefix)} ({name})";
                        detail = $"Oscillator {o} has no broadening and sits at {t.PositionEv:0.00} eV inside the spectrum the data samples: " +
                                 "the index is singular there. Switch it off and refit.";
                        if (Fitted(t.StrengthKey)) action = new ReportAction(ReportActionKind.RemoveUnphysicalOscillator, t.StrengthKey);
                    }
                    else
                    {
                        title = $"Unphysical: negative oscillator {o}{In(prefix)} ({name})";
                        detail = $"Oscillator {o} has a negative strength: it adds gain (ε₂ < 0), which no passive film has. Switch it off and refit.";
                        if (fitted) action = new ReportAction(ReportActionKind.RemoveUnphysicalOscillator, t.StrengthKey);
                    }

                    if (action == null) detail += FixedSentence;
                    Add(new ModelFinding(ReportCategory.Reliability, 2, title, detail, action) { Measured = t.Label + fold + suffix });
                }

                return v;
            }

            foreach (var t in v.Terms)   // none counts
                Note("Negligible negative term", t.Label, $"{t.Label} changes the index by under {ModelReportMath.NegativeTermIndex} " +
                     "in the measured range: it can't be told from zero.");

            if (v.NegativeAbsorption)
            {
                bool nCause = v.NMin < -ModelReportMath.NegativeNFail
                              && !(v.KappaMin < -(tabulated ? ModelReportMath.TableNegativeKFail : ModelReportMath.NegativeKFail));
                string measured = nCause ? $"{prefix}n < 0 at {lam(v.NMinNm)} nm" : $"{prefix}k < 0 at {lam(v.KappaNm)} nm" + (tabulated ? " (table)" : "");
                string detail = nCause ? $"The index is negative near {lam(v.NMinNm)} nm: not a physical refractive index."
                    : $"k is negative near {lam(v.KappaNm)} nm ({v.KappaMin:0.000}): the film would amplify light." +
                      (tabulated ? " Correct or replace the table." : "");
                Add(new ModelFinding(ReportCategory.Reliability, 2, $"Unphysical: negative absorption{In(prefix)} ({name})", detail, null)
                    { Measured = measured + suffix });
                return v;
            }

            if (tabulated)
            {
                if (v.KappaMin < -ModelReportMath.NegativeKFail)
                    Note("Slightly negative k in table", $"{prefix}k < 0 at {lam(v.KappaNm)} nm",
                        $"The table's k dips to {v.KappaMin:0.0000} near {lam(v.KappaNm)} nm: slightly negative, within what a table's rounding allows.");
                return v;
            }

            var kk = v.Kk;
            if (kk.Path == PhysicalityCheck.KkPath.Skipped)
            {
                if (kk.SkipReason is "unresolved narrow term" or "undefined values")
                    Note("Kramers-Kronig not checked", kk.SkipReason,
                        kk.SkipReason == "undefined values" ? "The optical constants are undefined at some wavelengths, so the Kramers-Kronig test could not run."
                            : "A term is narrower than the test's grid resolves, so the Kramers-Kronig test could not run.");
                return v;
            }

            if (kk.Path == PhysicalityCheck.KkPath.Analytic) return v;
            double l = judged != null ? Math.Max(0, judged(kk)) : kk.L;
            string range = double.IsFinite(kk.ShortNm) ? $"{kk.ShortNm:0}–{kk.LongNm:0} nm" : "in range";
            if (l > ModelReportMath.KkFailIndex)
            {
                string cause = kk.Cause switch
                {
                    PhysicalityCheck.KkCause.FallsTransparent =>
                        $"n falls toward the UV where the film does not absorb ({range}); absorption outside the range can only make it rise.",
                    PhysicalityCheck.KkCause.FallsAbsorbing => $"n does not follow the film's own absorption ({range}).",
                    PhysicalityCheck.KkCause.BelowOneTransparent =>
                        $"The index is below 1 where the film does not absorb ({range}) and does not rise steeply enough with photon energy: " +
                        "no passive material has these n and k.",
                    _ => $"The index is too low for the film's absorption ({range}), as if ε∞ were below 1.",
                };
                string fix = kkFix?.Invoke() ?? host switch
                {
                    OscillatorModel om when om.Params.Background.Einf.Value < 1 =>
                        $"Einf is {om.Params.Background.Einf.Value:0.###}: fix Einf at 1 or above and refit.",
                    BSplineModel b when b.Params.EpsInf.Value < 1 => $"EpsInf is {b.Params.EpsInf.Value:0.###}: fix EpsInf at 1 or above and refit.",
                    CauchyModel c when c.Params.kAmp.Value != 0 =>
                        "An exponential tail on this index is not Kramers-Kronig consistent: use a Tauc-Lorentz model.",
                    _ => "Fix the index at a known value, or add data.",
                };
                var action = kkAction;
                if (action == null && kkFix == null && host is CauchyModel cm && cm.Params.kAmp.Value != 0 && ReferenceEquals(mat, layer.Material is GradedModel g2 ? g2.Inner : layer.Material)
                    && string.IsNullOrEmpty(prefix) && opticsFitted)
                    action = new ReportAction(ReportActionKind.ConvertCauchyToTaucLorentz, LayerIndex: li);
                string detail = cause + " " + fix + (action == null && !opticsFitted ? FixedSentence : "");
                Add(new ModelFinding(ReportCategory.Reliability, 2, $"Unphysical: Kramers-Kronig{In(prefix)} ({name})", detail, action)
                    { Measured = $"{prefix}KK: index off by {l:0.000}{kLabel}{suffix}" });
                return v;
            }

            if (l > ModelReportMath.KkNoteIndex)
                Note("Slight Kramers-Kronig inconsistency", $"{prefix}KK: index off by {l:0.000}{kLabel}",
                    "The optical constants are slightly inconsistent with Kramers-Kronig, below the limit that counts.");
            switch (host)   // K ran and passed: an ε∞ below 1 is masked by the film's own absorption above the range
            {
                case OscillatorModel om when om.Params.Background.Einf.Value < 1 && judged == null:
                    Note("Einf below 1", $"{prefix}Einf {om.Params.Background.Einf.Value:0.###}",
                        $"Einf is {om.Params.Background.Einf.Value:0.###}, below 1, but the film's n and k still pass the Kramers-Kronig test: " +
                        "absorption above the measured range accounts for it.");
                    break;
                case BSplineModel b when b.Params.EpsInf.Value < 1 && judged == null:
                    Note("EpsInf below 1", $"{prefix}EpsInf {b.Params.EpsInf.Value:0.###}",
                        $"EpsInf is {b.Params.EpsInf.Value:0.###}, below 1, but the film's n and k still pass the Kramers-Kronig test: " +
                        "absorption above the measured range accounts for it.");
                    break;
            }

            return v;
        }

        // the effective medium itself (a roughness layer, an EMA film): not finite or with gain while its parts are physical
        void Mixture(EMAModel ema)
        {
            try
            {
                double h = 0.005;
                int count = Math.Max(2, (int)Math.Ceiling((span.SMax - span.SMin) / h) + 1);
                var e = Enumerable.Range(0, count).Select(i => span.SMin + i * (span.SMax - span.SMin) / (count - 1)).ToArray();
                var wl = e.Select(x => PhysicalityCheck.Hc / x).ToArray();
                var n = LayerChain.For(m, wl).Get(li);
                var (bad, kMin, kNm, nMin) = PhysicalityCheck.MixtureCheck(n, e);
                bool wrong = bad > 0 || kMin < -ModelReportMath.NegativeKFail || nMin < -ModelReportMath.NegativeNFail;
                if (!wrong || capped.Contains((m, li))) return;
                if (ema.Params.Constituents.Any(c => c.CoupledLayerIndex >= 0 && capped.Contains((m, c.CoupledLayerIndex)))) return;
                Note("EMA mixing gave a non-physical result", bad > 0 ? $"undefined at {bad} wavelengths" : $"gain at {kNm:0} nm",
                    $"The {ema.Method} mixing result is not finite or amplifies light at {(bad > 0 ? bad : 1)} of {count} wavelengths although " +
                    "its constituents are physical: a limit of the mixing solver, not of the fit.");
            }
            catch
            {
                // the layer's context could not be built: nothing to judge
            }
        }

        switch (layer.Material)
        {
            case EMAModel { IsRoughness: true } rough:
                Mixture(rough);
                break;

            case EMAModel ema:
            {
                var parts = ema.Params.Constituents;
                for (int c = 0; c < parts.Count; c++)
                {
                    var f = parts[c].Fraction;
                    if (f == null) continue;
                    double share = f.Max > 1.5 ? f.Value / 100.0 : f.Value;
                    if (share < -1e-9 || share > 1 + 1e-9)
                    {
                        Add(new ModelFinding(ReportCategory.Reliability, 2, $"Unphysical: EMA fraction outside 0–100 % ({name})",
                            "A mixture's fractions must lie between 0 and 100 %: this one is not a physical mixture.", null)
                            { Measured = $"%Mat{c + 1} {share * 100:0.#} %{suffix}" });
                        break;
                    }
                }

                if (ema.Method == EMAMethod.Bruggeman && ema.Params.Depol is { } dp && (dp.Value <= 0 || dp.Value > 1))
                    Add(new ModelFinding(ReportCategory.Reliability, 2, $"Unphysical: EMA depolarization outside 0–1 ({name})",
                        "The depolarization factor must lie in (0, 1]: this one is not a physical mixture.", null)
                        { Measured = $"Depol {dp.Value:0.###}{suffix}" });
                for (int c = 0; c < parts.Count; c++)
                    if (parts[c].Material is { } inner && inner is not VoidModel)
                        Item(inner, $"M{c + 1}.", tabulated: inner is TabulatedModel);
                Mixture(ema);
                break;
            }

            case UniaxialModel uni:
            {
                if (uni.MaterialXY == null) break;
                var xy = Item(uni.MaterialXY, "XY.", tabulated: uni.MaterialXY is TabulatedModel);
                if (!uni.DifferenceMode)
                {
                    if (uni.Biaxial && uni.MaterialY != null) Item(uni.MaterialY, "Y.", tabulated: uni.MaterialY is TabulatedModel);
                    if (uni.MaterialZ != null) Item(uni.MaterialZ, "Z.", tabulated: uni.MaterialZ is TabulatedModel);
                }
                else if (xy != null && uni.MaterialXY is not TabulatedModel
                         && (uni.DiffA.Value != 0 || uni.DiffB.Value != 0 || uni.DiffC.Value != 0
                             || Fitted($"dA.Layer{li}") || Fitted($"dB.Layer{li}") || Fitted($"dC.Layer{li}")))
                {
                    double lXy = xy.Kk.Path is PhysicalityCheck.KkPath.Numeric or PhysicalityCheck.KkPath.Transparent ? xy.Kk.L : 0;
                    Item(uni, "", extraordinaryOf: uni, kLabel: " (extraordinary)", judged: k => k.L - lXy,
                        kkFix: () => "Reduce the anisotropy offsets (dA, dB, dC).");
                }
                break;
            }

            case GradedModel g:
            {
                var inner = g.Inner;
                if (inner == null) break;
                bool table = inner is TabulatedModel;
                var hostV = Item(inner, "", tabulated: table);
                if (table || hostV == null || hostV.TermsCount || hostV.NegativeAbsorption) break;
                if (hostV.Kk.Path == PhysicalityCheck.KkPath.Skipped) break;
                if (hostV.Kk.L > ModelReportMath.KkFailIndex) break;
                int slices = g.SliceCount, low = 0;
                double s = double.PositiveInfinity;
                for (int j = 0; j < slices; j++)
                {
                    double sj = g.SliceIndex(Complex.One, j, slices).Real;
                    if (sj < s) { s = sj; low = j; }
                }

                if (!(s < 1) || !(s > 0)) break;
                double l2Host = hostV.Kk.Path is PhysicalityCheck.KkPath.Numeric or PhysicalityCheck.KkPath.Transparent ? hostV.Kk.L2 : 0;
                bool top = low < slices / 2.0;
                bool gradingFitted = g.Type == GradeType.Linear ? Fitted($"Inhomog.Layer{li}") : Fitted($"GradTop.Layer{li}") || Fitted($"GradBot.Layer{li}");
                double sv = s;
                Item(inner, "", scale: s, kLabel: top ? " (graded top)" : " (graded bottom)", judged: k => k.L2 - sv * l2Host,
                    kkFix: () => $"The grading lowers the {(top ? "top" : "bottom")} slice to ×{sv:0.###} of the film's index: reduce or remove the grading.",
                    kkAction: gradingFitted ? new ReportAction(ReportActionKind.RemoveGrading, LayerIndex: li) : null);
                break;
            }

            case TabulatedModel:
                Item(layer.Material, "", tabulated: true);
                break;

            case OscillatorModel or CauchyModel or CauchyFsModel or BSplineModel:
                Item(layer.Material, "");
                break;
        }
    }

    /// <summary>Layer <paramref name="li"/> has per-sample optics: a non-thickness parameter designated per sample.</summary>
    private static bool PerSampleOptics(Dictionary<string, FitParameter> meta, ModelObject m, int li) =>
        meta.Values.Any(fp => fp.LayerIndex == li && !ReferenceEquals(fp.Ref, m.Layers[li].Thickness) && fp.Ref.IsMSA);

    /// <summary>Layer <paramref name="li"/>'s optics vary: a non-thickness parameter is fitted or coupled.</summary>
    private static bool OpticsVary(Dictionary<string, FitParameter> meta, ModelObject m, int li) =>
        meta.Values.Any(fp => fp.LayerIndex == li && !ReferenceEquals(fp.Ref, m.Layers[li].Thickness)
                              && (fp.Ref.Fit || !string.IsNullOrEmpty(fp.Ref.CoupledTo)));
}
