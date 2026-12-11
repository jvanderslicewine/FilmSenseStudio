#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Context;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Analysis;

/// <summary>An FS Studio model written as an FS-1 model, with the layer files it needs.</summary>
public sealed class FsModelExport
{
    public string Text { get; set; } = "";

    /// <summary>Layer files to write next to the model: file name (no extension) → contents.</summary>
    public Dictionary<string, string> LayerFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What could not be written exactly, in plain language.</summary>
    public List<string> Notes { get; } = new();
}

/// <summary>
/// Writes an FS Studio model as an FS-1 "Film_Sense_Model" file (the layout of AnalMod.cpp SaveModel), the reverse
/// of <see cref="FsModelImporter"/>: materials with an FS-1 layer type keep their parameters and fit setup; any
/// other material becomes a fixed n,k table. The instrument opens a layer file for every layer name (its own
/// library first, then the model's folder), so a layer that is not an FS-1 library layer of the same type gets a
/// layer file of its own, written next to the model.
/// </summary>
public static class FsModelWriter
{
    private const string Nl = "\r\n";
    private static readonly double[] Grid = Enumerable.Range(0, 906).Select(i => 190.0 + 2 * i).ToArray();   // 190-2000 nm

    /// <summary>Builds the export. <paramref name="samples"/> are the multi-sample set's models (for the
    /// per-sample thicknesses); <paramref name="targetFolder"/> is where the files will go;
    /// <paramref name="libraryFolders"/> stand for the instrument's own layer library
    /// (<see cref="MaterialLibrary.InstrumentLibraryFolders"/>): a layer found there is referenced by name, any other
    /// gets a layer file next to the model.</summary>
    public static FsModelExport Build(ModelObject model, string targetFolder, IReadOnlyList<string> libraryFolders,
        IReadOnlyList<ModelObject>? samples = null)
        => new Writer(model, targetFolder, libraryFolders, samples).Run();

    /// <summary>Writes the model and its layer files (an identical existing layer file is left alone).</summary>
    public static void Save(FsModelExport export, string path)
    {
        string folder = Path.GetDirectoryName(path) ?? "";
        foreach (var (name, text) in export.LayerFiles)
        {
            string file = Path.Combine(folder, name + ".txt");
            if (!File.Exists(file) || File.ReadAllText(file) != text) File.WriteAllText(file, text);
        }
        File.WriteAllText(path, export.Text);
    }

    private sealed class Writer
    {
        private readonly ModelObject _m;
        private readonly string _folder;
        private readonly IReadOnlyList<string> _libraries;
        private readonly IReadOnlyList<ModelObject>? _samples;
        private readonly FsModelExport _out = new();
        private readonly Dictionary<Parameter, string> _fitNames = new(ReferenceEqualityComparer.Instance);
        private List<(string Fs1Name, TabulatedParameters Table)>? _libraryTables;
        private LayerChain? _chain;
        private int _nBot;
        // FS-1 roughness always sits on top of the film. A model using stealing (the film under the roughness gives up
        // half of it) is written with that film thinner by half the roughness, which is the same model in FS-1 terms.
        private LayerModel? _shiftLayer;
        private double _shift;

        public Writer(ModelObject m, string folder, IReadOnlyList<string> libraries, IReadOnlyList<ModelObject>? samples)
        {
            _m = m; _folder = folder; _libraries = libraries; _samples = samples;
        }

        public FsModelExport Run()
        {
            var layers = _m.Layers;
            if (layers.Count == 0 || !layers[0].IsSubstrate) throw new InvalidOperationException("The model has no substrate to export.");
            bool rough = layers.Count > 1 && layers[^1].Material is EMAModel { IsRoughness: true };
            int films = layers.Count - 1 - (rough ? 1 : 0);
            if (rough && films >= 1 && (_m.RoughnessStealingEnabled ?? Services.AnalysisSettings.Current.RoughnessStealing))
            {
                _shiftLayer = layers[films];
                _shift = 0.5 * layers[^1].Thickness.Value;
            }
            var back = _m.BacksideLayers;
            _nBot = back.Count;

            var blocks = new List<string>();
            for (int b = back.Count - 1; b >= 0; b--) blocks.Add(Block(back[b], -(b + 1), layers.Count + b));
            blocks.Add(Block(layers[0], 0, 0));
            for (int k = 1; k <= films; k++) blocks.Add(Block(layers[k], k, k));

            int useRough = 0;
            if (rough)
            {
                var rl = layers[^1];
                var ema = (EMAModel)rl.Material;
                double voidPct = 100 * (ema.Params.Constituents.FirstOrDefault(c => c.IsVoid)?.Fraction.Value ?? 0.5);
                useRough = Math.Abs(voidPct - 50) > 1e-9 ? 2 : 1;
                _fitNames[rl.Thickness] = "Rough(nm)";
                blocks.Add("Rough" + Nl + TypeLine(3, useRough == 2 ? 1 : 0, 0, default, "", 0, default, null) + Nl + Line(rl.Thickness) +
                           (useRough == 2 ? Nl + Line(false, voidPct, 0, 100, -1) : ""));
            }

            ModelLevelNotes();
            var (analMode, msLines) = MultiSample(films);
            var text = new List<string> { FsModelFile.Tag, "Comment Line", Settings(films, back.Count, useRough, analMode) };
            text.AddRange(msLines);
            text.AddRange(blocks);
            text.Add(new string('\t', 20));   // MaxRenameParms empty names
            _out.Text = string.Join(Nl, text) + Nl;
            return _out;
        }

        private string Settings(int films, int nBot, int useRough, int analMode)
        {
            var a = _m.AngleOffsetDeg;
            var bs = _m.BacksidePercent;
            var wb = _m.DeltaOffset1;
            bool bsOn = _m.IncludeBacksideReflection;
            bool wbOn = _m.DeltaOffsetEnabled;
            var f = new object[]
            {
                films, nBot, useRough, 0, _m.LedCorrectionEnabled ? 4 : 0, bsOn ? 1 : 0, analMode, 0, 5, 0,
                0.0, 0.0, 0.0, 0.0, 0, 0, 1.332, 0.0022, 0, 0, 0, 0, 0.05, 633.0, 0, 1, 1, 1.0, 0,
                bsOn ? bs.Value : 100.0, bsOn && bs.Fit ? 1 : 0, 0, 0, 0, 0,
                wbOn ? wb.Value : 0.0, wbOn && wb.Fit ? 1 : 0, 0.0, 0,
            };
            if (bsOn) _fitNames[bs] = "%BackRefl";
            if (wbOn) _fitNames[wb] = "WinBiref";
            if (a.Fit) _fitNames[a] = "Angle";
            // The wavelength shift (ModelObject.WavelengthShiftNm) is not written and FsModelImporter reads none: the
            // FS-1 model format has no such term. ModelLevelNotes says so when the model uses it.
            return string.Join("\t", f.Select(x => x is double d ? F(d) : Convert.ToString(x, CultureInfo.InvariantCulture)));
        }

        private void ModelLevelNotes()
        {
            if (_m.ThicknessNonUniformityEnabled) _out.Notes.Add("Thickness non-uniformity was not exported (FS-1 sets it up differently).");
            if (_m.AngleSpreadEnabled) _out.Notes.Add("Angle spread was not exported.");
            if (_m.WavelengthShiftNm is { } ws && (ws.Value != 0 || ws.Fit))
                _out.Notes.Add("The wavelength shift was not exported (FS-1 has no such term).");
            if (_m.DeltaOffsetEnabled && (_m.DeltaOffset2.Value != 0 || _m.DeltaOffset2.Fit))
                _out.Notes.Add("FS-1 has only the first delta-offset term (window birefringence); the second was not exported.");
            if (_shiftLayer != null && _shift != 0)
                _out.Notes.Add($"FS-1 roughness sits on top of the film: '{_shiftLayer.Name}' was written {F(_shift)} nm thinner (its thickness without half the roughness), so the model is the same.");
        }

        /// <summary>FS-1 multi-sample mode: one per-sample thickness (plus up to four more parameters by fit name).</summary>
        private (int Mode, List<string> Lines) MultiSample(int films)
        {
            var lines = new List<string>();
            // FS-1's per-sample layer is normally the top film; any other per-sample parameter goes by its fit name.
            int idx = Enumerable.Range(1, films).LastOrDefault(k => _m.Layers[k].Thickness.IsMSA);
            if (idx == 0) return (0, lines);

            int n = Math.Max(2, _samples?.Count ?? 0);
            var extra = _fitNames.Where(kv => kv.Key.IsMSA && !ReferenceEquals(kv.Key, _m.Layers[idx].Thickness)).Select(kv => kv.Value).Distinct().ToList();
            if (extra.Count > 4) _out.Notes.Add($"FS-1 allows four more per-sample parameters; {string.Join(", ", extra.Skip(4))} were not exported as per-sample.");
            var names = extra.Take(4).Concat(Enumerable.Repeat("(none)", 4)).Take(4).Select(s => $"\"{s}\"");

            lines.Add($"{n}\t{(idx == films ? 0 : idx)}\t{string.Join("\t", names)}");
            lines.Add(string.Join("", Enumerable.Range(0, n).Select(i => i + "\t")));
            var th = _m.Layers[idx].Thickness;
            for (int s = 1; s < n; s++)
            {
                double v = _samples != null && s < _samples.Count && idx < _samples[s].Layers.Count ? _samples[s].Layers[idx].Thickness.Value : th.Value;
                if (ReferenceEquals(_m.Layers[idx], _shiftLayer)) v -= _shift;
                lines.Add($"{F(v)}\t{(th.Fit ? 1 : 0)}");
            }
            return (2, lines);
        }

        // ---- Layers ------------------------------------------------------------------------------------

        /// <summary>One layer block: name, type line, thickness (angle) line, parameter lines.</summary>
        private string Block(LayerModel layer, int fsNo, int combined)
        {
            if (layer.MissingMaterial != null)
                _out.Notes.Add($"Layer '{layer.Name}' still has no material (its layer file '{layer.MissingMaterial}' was not found); it was written as its placeholder.");
            if (layer.Material is UniaxialModel { NeedsFullMatrix: true } turned)
                _out.Notes.Add($"Layer '{layer.Name}': FS-1 has uniaxial layers with the optic axis along the surface normal only; "
                    + (turned.Biaxial ? "its orientation and its Y index were not exported." : "its orientation was not exported."));
            var mat = layer.Material;
            int gradeLayer = 0;
            Parameter? grade = null;
            if (mat is GradedModel g)
            {
                if (g.Type == GradeType.Linear && fsNo != 0)
                {
                    gradeLayer = 1;
                    grade = Scaled(g.Inhomogeneity, 0.9);   // FS-1 states the change between the outermost of 10 sublayers
                    _fitNames[g.Inhomogeneity] = $"%Grade.{fsNo}";
                    if (g.SliceCount != 10) _out.Notes.Add($"Layer '{layer.Name}': FS-1 grades in 10 sublayers ({g.SliceCount} here).");
                }
                else
                {
                    _out.Notes.Add($"Layer '{layer.Name}': this grade profile has no FS-1 equivalent and was left out.");
                }
                mat = g.Inner;
            }

            int mixLayer = 0;
            Parameter? mix = null;
            string mixName = "(none)";
            var core = mat;
            int coupledTo = int.MinValue;
            // An interfacial layer is the FS-1's own type (its neighbors mixed), not a mix of a core material.
            var interfacial = fsNo > 0 && mat is EMAModel { IsInterfacialLayer: true, Params.Constituents.Count: 2 } im ? im : null;
            if (interfacial == null && mat is EMAModel ema && !ema.IsRoughness)
            {
                var cs = ema.Params.Constituents;
                bool bruggeman2 = ema.Method == EMAMethod.Bruggeman && cs.Count == 2 && Math.Abs(ema.Params.EffectiveDepolarization - 1.0 / 3.0) < 1e-6
                                  && !cs[0].IsVoid && cs[1].CoupledLayerIndex < 0;
                if (bruggeman2)
                {
                    mixLayer = 1;
                    mix = cs[1].Fraction.Max > 1.5 ? cs[1].Fraction : Scaled(cs[1].Fraction, 100);
                    mixName = cs[1].IsVoid || cs[1].Material == null ? "Void" : TableName(cs[1].Material, cs[1].DisplayLabel ?? "Mix", null);
                    _fitNames[cs[1].Fraction] = $"%{mixName}.{fsNo}";
                    if (cs[0].CoupledLayerIndex >= 0) coupledTo = cs[0].CoupledLayerIndex;
                    else core = cs[0].Material!;
                }
            }
            if (mat is CoupledModel { TargetSampleIndex: < 0 } cm) coupledTo = cm.TargetLayerIndex;

            string name;
            FsLayerType type;
            var parms = new List<(Parameter P, string Line)>();
            var nkW = new List<double>();
            if (interfacial == null && coupledTo == int.MinValue && CoupledCopy(core) is { } copyOf) coupledTo = copyOf;
            if (interfacial != null)
            {
                type = FsLayerType.Interfacial;
                name = "Interfacial";
                var frac = interfacial.Params.Constituents[1].Fraction;
                parms.Add((frac, Line(frac)));
                _fitNames[frac] = $"{FsModelImporter.ParmNames[type][0]}.{fsNo - _nBot}";
            }
            else if (coupledTo != int.MinValue)
            {
                type = FsLayerType.Coupled;
                name = "Coupled";
                parms.Add((new Parameter("Layer #", 0, false, 0, 0), Line(false, FsNumber(coupledTo), 0, 0, 0)));
            }
            else if (Core(core, out type, LibraryType(layer.Name) is "CAUCHY_X" or "CAUCHY_X_UNI") is { } values)
            {
                foreach (var (p, line, j) in values.Select((v, j) => (v.P, v.Line, j)))
                {
                    parms.Add((p, line));
                    if (FsModelImporter.ParmNames.TryGetValue(type, out var pn) && j < pn.Length)
                        _fitNames[p] = fsNo >= 0 ? $"{pn[j]}.{fsNo - _nBot}" : $"{pn[j]}.B{-fsNo - _nBot}";
                }
                if (values.Any(v => !string.IsNullOrEmpty(v.P.CoupledTo)))
                    _out.Notes.Add($"Layer '{layer.Name}': parameter couplings were not exported (their current values were).");
                name = ParametricName(layer.Name, type, values.Select(v => v.Value).ToList());
            }
            else if (core is TabulatedModel t)
            {
                type = FsLayerType.Tabulated;
                name = TableName(t, layer.Name, null);
            }
            else
            {
                // No FS-1 type: a fixed n,k table of what this layer computes (mix included).
                bool aniso = mat is UniaxialModel;
                type = aniso ? FsLayerType.TabUniaxial : FsLayerType.Tabulated;
                name = aniso ? UniaxialTableName((UniaxialModel)mat, layer.Name, combined) : TableName(mat, layer.Name, combined);
                mixLayer = 0; mix = null; mixName = "(none)";
                _out.Notes.Add($"Layer '{layer.Name}' ({mat.DisplayName}) has no FS-1 layer type; it was written as a fixed n,k table.");
            }

            string thick = fsNo == 0 ? AngleLine() : ReferenceEquals(layer, _shiftLayer) ? Shifted(layer.Thickness) : Line(layer.Thickness);
            if (fsNo > 0) _fitNames[layer.Thickness] = $"Thick(nm).{fsNo}";
            var sb = new List<string> { name, TypeLine((int)type, parms.Count, mixLayer, mix, mixName, gradeLayer, grade, nkW), thick };
            sb.AddRange(parms.Select(x => x.Line));
            return string.Join(Nl, sb);
        }

        /// <summary>The thickness line of the film under the roughness, without half the roughness (see <see cref="_shift"/>).</summary>
        private string Shifted(Parameter p) =>
            Line(p.Fit, p.Value - _shift, Math.Max(0, p.Min - _shift), Math.Max(0, p.Max - _shift), Incr(p));

        private string AngleLine()
        {
            var a = _m.AngleOffsetDeg;
            return a.Fit ? Line(true, 65 + a.Value, 65 + a.Min, 65 + a.Max, -1) : Line(false, 65, 50, 80, -1);
        }

        /// <summary>FS-1 layer number for a list index: front layers by position (substrate 0), backside −k.</summary>
        private int FsNumber(int listIndex) => listIndex < _m.Layers.Count ? listIndex : -(listIndex - _m.Layers.Count + 1);

        /// <summary>A material copied from another layer with every parameter coupled to it (how an FS-1 layer coupled
        /// to a layer above it is opened): returns that layer's list index, so it writes back as a coupled layer.</summary>
        private int? CoupledCopy(IMaterialModel m)
        {
            var ps = Params(m);
            if (ps.Count == 0 || ps.Any(p => string.IsNullOrEmpty(p.CoupledTo))) return null;
            var targets = ps.Select(p => p.CoupledTo!.Split(".Layer")).Select(s => s.Length == 2 && int.TryParse(s[1], out int t) ? t : -1).Distinct().ToList();
            return targets.Count == 1 && targets[0] >= 0 ? targets[0] : null;
        }

        private static List<Parameter> Params(IMaterialModel m)
        {
            var one = new ModelObject();
            one.Layers.Add(new LayerModel("x", 0, m, new Parameter("Thickness", 0, false, 0, 1), "#000000", isSubstrate: false));
            return Optimization.Optimize.CollectAllParamsForModel(one).Values
                .Where(fp => fp.LayerIndex == 0 && !ReferenceEquals(fp.Ref, one.Layers[0].Thickness)).Select(fp => fp.Ref).ToList();
        }

        /// <summary>The FS-1 type and parameter lines for a material with an exact FS-1 equivalent, else null.</summary>
        private List<(Parameter P, string Line, double Value)>? Core(IMaterialModel m, out FsLayerType type, bool extended = false)
        {
            type = FsLayerType.Tabulated;
            var rows = new List<(Parameter P, string Line, double Value)>();
            void Add(Parameter p) => rows.Add((p, Line(p), p.Value));
            void AddScaled(Parameter p, string line, double value) => rows.Add((p, line, value));

            switch (m)
            {
                case CauchyFsModel c:
                {
                    bool x = c.Params.UsesCauchyXTerms || extended;   // keep an FS-1 Cauchy_X layer in its own form
                    type = x ? FsLayerType.CauchyX : FsLayerType.Cauchy;
                    if (x) { Add(c.Params.N633); Add(c.Params.Nslope); Add(c.Params.Cn); Add(c.Params.Dn); Add(c.Params.K633); Add(c.Params.Kslope); }
                    else { Add(c.Params.N633); Add(c.Params.Nslope); Add(c.Params.K633); Add(c.Params.Kslope); }
                    return rows;
                }
                case UniaxialModel { DifferenceMode: true, MaterialXY: CauchyFsModel c } u when u.DiffC.Value == 0 && !u.DiffC.Fit:
                {
                    // FS Studio n_z − n_xy = dA + dB/λ²(µm); FS-1 = diff + slope·[(1000/λ)² − (1000/633)²].
                    const double W0Sq = (1000.0 / 633.0) * (1000.0 / 633.0);
                    var xy = Core(c, out var xyType, extended)!;
                    type = xyType == FsLayerType.CauchyX ? FsLayerType.CauchyXUni : FsLayerType.CauchyUniaxial;
                    rows.AddRange(xy);
                    double shift = u.DiffB.Value * W0Sq;
                    AddScaled(u.DiffA, Line(u.DiffA.Fit, u.DiffA.Value + shift, u.DiffA.Min + shift, u.DiffA.Max + shift, Incr(u.DiffA)), u.DiffA.Value + shift);
                    Add(u.DiffB);
                    return rows;
                }
                case CauchyModel cm when cm.Params.D.Value != 0 || cm.Params.D.Fit:
                    return null;   // FS-1's CAUCHY_W has no λ² term
                case CauchyModel cm:
                {
                    type = FsLayerType.CauchyW;
                    var q = cm.Params;
                    Add(q.A); Add(q.B); Add(q.C); Add(q.kAmp); Add(q.Exp);
                    double ck = q.Eg.Value != 0 ? 1240.0 / q.Eg.Value : 0;
                    AddScaled(q.Eg, Line(q.Eg.Fit, ck, q.Eg.Max > 0 ? 1240.0 / q.Eg.Max : 0, q.Eg.Min > 0 ? 1240.0 / q.Eg.Min : 0, -1), ck);
                    return rows;
                }
                case OscillatorModel o:
                    return Oscillators(o, out type);
                default:
                    return null;
            }
        }

        private List<(Parameter P, string Line, double Value)>? Oscillators(OscillatorModel o, out FsLayerType type)
        {
            type = FsLayerType.Tabulated;
            var bg = o.Params.Background;
            if (bg.UVAmp.Value != 0 || bg.UVAmp.Fit || bg.IRAmp.Value != 0 || bg.IRAmp.Fit) return null;
            var osc = o.Params.Oscillators.Where(x => x.Enabled).ToList();
            var drude = osc.OfType<DrudeOscillator>().ToList();
            var tl = osc.OfType<TaucLorentzOscillator>().ToList();
            var lor = osc.OfType<LorentzOscillator>().ToList();
            if (drude.Count + tl.Count + lor.Count != osc.Count) return null;   // Gaussian, Cody-Lorentz, ...

            var rows = new List<(Parameter P, string Line, double Value)>();
            void Add(Parameter p) => rows.Add((p, Line(p), p.Value));
            void Zero() => rows.Add((new Parameter("-", 0, false, 0, 0), Line(false, 0, 0, 0, 0), 0));

            // Sellmeier: undamped Lorentz poles only. B = Amp, C = (1.24/En)² µm²; Einf − 1 is a C = 0 term.
            bool extra = Math.Abs(bg.Einf.Value - 1) > 1e-12 || bg.Einf.Fit;
            if (drude.Count == 0 && tl.Count == 0 && lor.Count > 0 && lor.All(l => l.Br.Value == 0 && !l.Br.Fit)
                && lor.Count + (extra ? 1 : 0) <= 3 && !bg.Einf.Fit)
            {
                type = FsLayerType.Sellmeier;
                foreach (var l in lor)
                {
                    Add(l.Amp);
                    double c = Math.Pow(1.24 / l.En.Value, 2);
                    rows.Add((l.En, Line(l.En.Fit, c, l.En.Max > 0 ? Math.Pow(1.24 / l.En.Max, 2) : 0, l.En.Min > 0 ? Math.Pow(1.24 / l.En.Min, 2) : 0, -1), c));
                }
                if (extra) { rows.Add((bg.Einf, Line(false, bg.Einf.Value - 1, 0, 0, 0), bg.Einf.Value - 1)); Zero(); }
                while (rows.Count < 6) Zero();
                return rows;
            }

            if (drude.Count > 1 || tl.Count > 1 || lor.Count > 2 || (tl.Count == 1 && lor.Count > 1)) return null;
            void DrudeRows() { if (drude.Count == 1) { Add(drude[0].Ep); Add(drude[0].Br); } else { Zero(); Zero(); } }
            void LorRow(LorentzOscillator? l) { if (l != null) { Add(l.Amp); Add(l.En); Add(l.Br); } else { Zero(); Zero(); Zero(); } }
            void TlRows() { var t = tl[0]; Add(t.Amp); Add(t.En); Add(t.Br); Add(t.Eg); }

            if (tl.Count == 1 && drude.Count == 0 && lor.Count == 0)
            {
                type = FsLayerType.TaucLorentz;
                Add(bg.Einf); TlRows();
            }
            else if (tl.Count == 1)
            {
                type = FsLayerType.MultiOsc;
                DrudeRows(); Add(bg.Einf); TlRows(); LorRow(lor.FirstOrDefault());
            }
            else
            {
                type = FsLayerType.DrudeLorentz;
                DrudeRows(); Add(bg.Einf); LorRow(lor.ElementAtOrDefault(0)); LorRow(lor.ElementAtOrDefault(1));
            }
            return rows;
        }

        // ---- Layer files ---------------------------------------------------------------------------------

        /// <summary>The layer name for a parametric layer: kept when the library has a layer of that name and
        /// type, otherwise a layer file of that type is written next to the model.</summary>
        private string ParametricName(string layerName, FsLayerType type, List<double> values)
        {
            string token = TypeToken(type);
            if (LibraryType(layerName) == token) return layerName;
            string body = $"Film_Sense_Layer {token}{Nl}{layerName}{Nl}{string.Join("\t", values.Select(F))}{Nl}";
            return Companion(layerName, body);
        }

        /// <summary>A tabulated material's layer name: the FS-1 library layer with the same table, else a layer file.</summary>
        private string TableName(IMaterialModel m, string layerName, int? combined)
        {
            if (m is TabulatedModel t)
            {
                foreach (var (fs1Name, table) in LibraryTables())
                    if (table.Wavelengths.SequenceEqual(t.Params.Wavelengths) && table.N.SequenceEqual(t.Params.N) && table.K.SequenceEqual(t.Params.K))
                        return fs1Name;
                var rows = t.Params.Wavelengths.Select((w, i) => $"{F(w)}\t{F(t.Params.N[i])}\t{F(t.Params.K[i])}");
                return Companion(layerName, $"Film_Sense_Layer{Nl}{layerName}{Nl}{string.Join(Nl, rows)}{Nl}");
            }
            var N = Evaluate(m, combined);
            var r = Grid.Select((w, i) => $"{F(w)}\t{F(N[i].Real)}\t{F(-N[i].Imaginary)}");
            return Companion(layerName, $"Film_Sense_Layer{Nl}{layerName} (from FS Studio){Nl}{string.Join(Nl, r)}{Nl}");
        }

        private string UniaxialTableName(UniaxialModel u, string layerName, int combined)
        {
            var ctx = Context(combined);
            var o = u.CalculateOpticalConstants(Grid, ctx).N;
            var e = u.CalculateExtraordinaryOpticalConstants(Grid, ctx).N;
            var r = Grid.Select((w, i) => $"{F(w)}\t{F(o[i].Real)}\t{F(-o[i].Imaginary)}\t{F(e[i].Real)}\t{F(-e[i].Imaginary)}");
            return Companion(layerName, $"Film_Sense_Layer TAB_UNIAXIAL{Nl}{layerName} (from FS Studio){Nl}{string.Join(Nl, r)}{Nl}");
        }

        /// <summary>Registers a layer file to write next to the model and returns its name: the layer's name made a
        /// valid file name, kept apart from library layer names (the instrument would load those instead) and from
        /// a different file already in the target folder.</summary>
        private string Companion(string layerName, string body)
        {
            string stem = string.Concat(layerName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
            if (stem.Length == 0) stem = "Layer";
            if (LibraryType(stem) != null) stem += " (FS Studio)";
            for (int n = 1; ; n++)
            {
                string name = n == 1 ? stem : $"{stem} ({n})";
                if (_out.LayerFiles.TryGetValue(name, out var existing))
                {
                    if (existing == body) return name;
                    continue;
                }
                string file = Path.Combine(_folder, name + ".txt");
                if (File.Exists(file) && File.ReadAllText(file) != body) continue;
                _out.LayerFiles[name] = body;
                return name;
            }
        }

        /// <summary>The library layer type token of an FS-1 layer name ("" = tabulated), or null when the library
        /// has no such layer.</summary>
        private string? LibraryType(string fs1Name)
        {
            string? path = FsModelImporter.FindLayerFile(fs1Name, "", _libraries);
            if (path == null) return null;
            try
            {
                using var r = new StreamReader(path);
                string first = (r.ReadLine() ?? "").Trim();
                return first.StartsWith("Film_Sense_Layer", StringComparison.Ordinal) ? first["Film_Sense_Layer".Length..].Trim().ToUpperInvariant() : null;
            }
            catch
            {
                return null;
            }
        }

        private List<(string, TabulatedParameters)> LibraryTables()
        {
            if (_libraryTables != null) return _libraryTables;
            _libraryTables = new();
            var fs1ByFile = FsModelImporter.RenamedLayers.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var folder in _libraries)
                foreach (var file in FsModelImporter.FilesUnder(folder, "*.txt"))
                {
                    try
                    {
                        if (MaterialFileLoader.Load(file).material is not TabulatedModel t) continue;
                        string stem = Path.GetFileNameWithoutExtension(file);
                        _libraryTables.Add((fs1ByFile.TryGetValue(stem, out var fs1) ? fs1 : stem, t.Params));
                    }
                    catch
                    {
                        // not a material file
                    }
                }
            return _libraryTables;
        }

        private static string TypeToken(FsLayerType t) => t switch
        {
            FsLayerType.Cauchy => "CAUCHY",
            FsLayerType.CauchyX => "CAUCHY_X",
            FsLayerType.CauchyXUni => "CAUCHY_X_UNI",
            FsLayerType.CauchyUniaxial => "CAUCHY_UNIAXIAL",
            FsLayerType.CauchyW => "CAUCHY_W",
            FsLayerType.Sellmeier => "SELLMEIER",
            FsLayerType.TaucLorentz => "TAUC-LORENTZ",
            FsLayerType.Drude => "DRUDE",
            FsLayerType.DrudeLorentz => "DRUDE-LORENTZ",
            FsLayerType.MultiOsc => "MULTI-OSC",
            FsLayerType.Coupled => "COUPLED",
            _ => "",
        };

        // ---- n,k evaluation (for tables) ------------------------------------------------------------------

        private Complex[] Evaluate(IMaterialModel m, int? combined) => m.CalculateOpticalConstants(Grid, Context(combined ?? 0)).N;

        /// <summary>The model's layers (front stack, then backside), each computed when a coupled layer or EMA
        /// constituent first reads it.</summary>
        private IOpticalContext Context(int combined)
            => _chain ??= LayerChain.For(_m, Grid);
    }

    // ---- Formatting --------------------------------------------------------------------------------------

    private static string TypeLine(int type, int nParms, int mixLayer, Parameter? mix, string mixName, int gradeLayer, Parameter? grade, List<double>? nkW)
    {
        string mixPart = mix == null ? "0.000000\t0\t0.000000\t0.000000\t0.000000" : $"{F(mix.Value)}\t{(mix.Fit ? 1 : 0)}\t{F(mix.Min)}\t{F(mix.Max)}\t{F(Incr(mix))}";
        string gradePart = grade == null ? "0.000000\t0.000000\t0.000000\t0.000000\t0" : $"{F(grade.Value)}\t{F(grade.Min)}\t{F(grade.Max)}\t{F(Incr(grade))}\t{(grade.Fit ? 1 : 0)}";
        string nk = nkW is { Count: > 0 } ? string.Concat(nkW.Select(w => "\t" + F(w))) : "";
        return $"{type}\t{nParms}\t{mixLayer}\t{mixPart}\t{gradeLayer}\t{gradePart}\t\"{mixName}\"{nk}";
    }

    private static string Line(Parameter p) => Line(p.Fit, p.Value, p.Min, p.Max, Incr(p));

    private static string Line(bool fit, double v, double min, double max, double incr)
        => $"{(fit ? 1 : 0)}\t{F(v)}\t{F(min)}\t{F(max)}\t{F(incr)}";

    /// <summary>FS-1 starts a bounded fit parameter with increment 0 at the middle of its range; −1 starts it from
    /// its value, as FS Studio does. A positive increment is a grid search on both.</summary>
    private static double Incr(Parameter p) => p.Increment > 0 ? p.Increment : -1;

    private static Parameter Scaled(Parameter p, double s)
        => new(p.Name, p.Value * s, p.Fit, Math.Min(p.Min * s, p.Max * s), Math.Max(p.Min * s, p.Max * s), p.Increment * Math.Abs(s));

    private static string F(double v) => v.ToString("0.0#########", CultureInfo.InvariantCulture);
}
