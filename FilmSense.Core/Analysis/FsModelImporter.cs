#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Analysis;

/// <summary>An FS-1 model converted to FS Studio's model.</summary>
public sealed class FsModelImport
{
    public ModelObject Model { get; } = new();

    /// <summary>Plain-language notes on settings converted with a different meaning, or not converted.</summary>
    public List<string> Notes { get; } = new();

    /// <summary>Layer files named by the model that were not found; those layers are red placeholders.</summary>
    public List<string> MissingMaterials { get; } = new();
}

/// <summary>
/// Converts an FS-1 "Film_Sense_Model" file (<see cref="FsModelFile"/>) into an FS Studio model with the same
/// optics and the same fit setup: values, fit flags, limits and grid-search increments carry over. Every
/// instrument layer type that has an exact FS Studio equivalent maps onto it:
/// <list type="bullet">
/// <item>Cauchy / Cauchy_X → Cauchy FS; the uniaxial versions → Uniaxial difference mode.</item>
/// <item>Sellmeier → Oscillator with undamped Lorentz poles (a Sellmeier term is exactly one).</item>
/// <item>Tauc-Lorentz, Drude, Drude-Lorentz, Multi-Osc → Oscillator (a Tauc-Lorentz with Eg = 0 is the instrument's Lorentz).</item>
/// <item>Tabulated layers load their layer file; n&amp;k nodes and library (LIB) layers become fixed n,k tables.</item>
/// <item>Coupled → Coupled; void/material mixing → EMA (Bruggeman); grading → Graded (10 slices).</item>
/// </list>
/// Layer files are looked for next to the model first (customer layers travel with their models), then in the
/// material library; a file that is not found leaves a red placeholder layer and is listed in
/// <see cref="FsModelImport.MissingMaterials"/>.
/// </summary>
public static class FsModelImporter
{
    public const string MissingColor = "#E5534B";

    /// <summary>FS-1 library layers whose FS Studio file has a different name. FS-1's "Si" is Jellison's data,
    /// while FS Studio's Si.txt is Herzinger's.</summary>
    internal static readonly Dictionary<string, string> RenamedLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Si"] = "Si_Jellison",
        ["Si (Herzinger)"] = "Si",
        ["SiO2 (Native, Herzinger)"] = "SiO2 (Native - Herzinger)",
        ["SiO2 (Thermal, Herzinger)"] = "SiO2 (Thermal - Herzinger)",
    };

    /// <summary>Converts the model at <paramref name="path"/>. <paramref name="chosenFiles"/> maps a layer-file
    /// name to a file the user picked for it (used before any search).</summary>
    public static FsModelImport Import(string path, IReadOnlyList<string> libraryFolders,
        IReadOnlyDictionary<string, string>? chosenFiles = null)
        => new Builder(FsModelFile.Parse(path), Path.GetDirectoryName(path) ?? "", libraryFolders, chosenFiles).Build();

    /// <summary>The layer file for an FS-1 layer name: the user's choice, then next to the model, then the library
    /// folders. The bundled library is searched with its category subfolders; any other folder (one the user added)
    /// only at its top level, as the Material Library lists it, so adding a big folder such as Documents doesn't make
    /// every lookup walk all of it.</summary>
    public static string? FindLayerFile(string name, string modelFolder, IReadOnlyList<string> libraryFolders,
        IReadOnlyDictionary<string, string>? chosenFiles = null)
    {
        if (chosenFiles != null && chosenFiles.TryGetValue(name, out var chosen) && File.Exists(chosen)) return chosen;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;

        string beside = Path.Combine(modelFolder, name + ".txt");
        if (IsLayerFile(beside)) return beside;

        string libName = (RenamedLayers.TryGetValue(name, out var renamed) ? renamed : name) + ".txt";
        foreach (var folder in libraryFolders)
        {
            string top = Path.Combine(folder, libName);
            string? hit = IsBundledLibrary(folder) ? FilesUnder(folder, libName).FirstOrDefault()
                : File.Exists(top) ? top : null;
            if (hit != null) return hit;
        }
        return null;
    }

    private static bool IsBundledLibrary(string folder)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(MaterialLibrary.FolderPath)), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The files matching <paramref name="pattern"/> in <paramref name="folder"/> and its subfolders. A
    /// subfolder that can't be read is skipped, and a missing or unreadable folder has none.</summary>
    internal static List<string> FilesUnder(string folder, string pattern)
    {
        try
        {
            if (!Directory.Exists(folder)) return new List<string>();
            return Directory.EnumerateFiles(folder, pattern,
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new List<string>();
        }
    }

    /// <summary>True for an FS-1 layer file ("Film_Sense_Layer" on line 1).</summary>
    internal static bool IsLayerFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var r = new StreamReader(path);
            return (r.ReadLine() ?? "").Contains("Film_Sense_Layer");
        }
        catch
        {
            return false;
        }
    }

    private sealed class Builder
    {
        private readonly FsRawModel _raw;
        private readonly string _folder;
        private readonly IReadOnlyList<string> _libraries;
        private readonly IReadOnlyDictionary<string, string>? _chosen;
        private readonly FsModelImport _result = new();
        private readonly Dictionary<string, Parameter> _byFitName = new(StringComparer.Ordinal);   // FS-1 fit names, for multi-sample
        private readonly List<Pending> _couplings = new();
        private readonly Dictionary<int, LayerModel> _byFsIndex = new();   // FS-1 layer number: 0 substrate, +k film k, -k backside k

        private sealed record Pending(LayerModel Layer, int Target, Action<int> Couple, Action<IMaterialModel> Copy);

        public Builder(FsRawModel raw, string folder, IReadOnlyList<string> libraries, IReadOnlyDictionary<string, string>? chosen)
        {
            _raw = raw; _folder = folder; _libraries = libraries; _chosen = chosen;
        }

        private ModelObject M => _result.Model;
        private string Units => _raw.ThickUnits == 1 ? "(A)" : "(nm)";

        public FsModelImport Build()
        {
            var raw = _raw;
            M.RoughnessStealingEnabled = false;   // FS-1 roughness sits on top of the film
            M.LedCorrectionEnabled = raw.BandwidthConv != 0;

            // Substrate: its value line is the angle of incidence. FS-1 fits the angle itself (starting from the
            // stored value, else the data's angle); FS Studio fits an offset from the data's angle.
            var sub = raw.Substrate!;
            var subLayer = LayerFactory.CreateSubstrate(Placeholder(), sub.Name);
            Fill(subLayer, sub, 0);
            M.Layers.Add(subLayer);
            if (sub.Thickness.Fit)
            {
                var a = M.AngleOffsetDeg;
                a.Value = 0; a.Fit = true;
                if (sub.Thickness.Bounded && sub.Thickness.Min < sub.Thickness.Max)
                {
                    a.Min = sub.Thickness.Min - sub.Thickness.Value;
                    a.Max = sub.Thickness.Max - sub.Thickness.Value;
                    Admit(a);
                }
                Register("Angle", a);
            }

            for (int k = 1; k <= raw.Films.Count; k++)
            {
                var f = raw.Films[k - 1];
                var layer = LayerFactory.CreateFilm(Placeholder(), k - 1, f.Name);
                Apply(layer.Thickness, f.Thickness);
                Register($"Thick{Units}.{k}", layer.Thickness);
                Fill(layer, f, k);
                // An interfacial layer the file gives no thickness limits takes FS Studio's (it may go below zero).
                if (!f.Thickness.Bounded) LayerFactory.ApplyInterfacialThicknessLimit(layer);
                M.Layers.Add(layer);
            }

            if (raw.Roughness is { } rough)
            {
                LayerFactory.AddRoughness(M);
                var rl = M.Layers[^1];
                Apply(rl.Thickness, rough.Thickness);
                Register($"Rough{Units}", rl.Thickness);
                if (raw.UseRough == 2 && rough.Parms.Count > 0 && rl.Material is EMAModel ema)
                {
                    double fv = rough.Parms[0].Value / 100.0;
                    foreach (var c in ema.Params.Constituents) c.Fraction.Value = c.IsVoid ? fv : 1 - fv;
                    if (rough.Parms[0].Fit)
                        _result.Notes.Add($"Roughness void fraction ({rough.Parms[0].Value:0.##} %) is fixed: FS Studio does not fit it.");
                }
            }

            for (int k = 1; k <= raw.Backside.Count; k++)
            {
                var b = raw.Backside[k - 1];
                var layer = LayerFactory.CreateFilm(Placeholder(), raw.Films.Count + k - 1, b.Name);
                Apply(layer.Thickness, b.Thickness);
                Register($"ThickB{Units}.{k}", layer.Thickness);
                Fill(layer, b, -k);
                M.BacksideLayers.Add(layer);
                if (b.Parms.Any(p => p.Fit) || b.Mix.Fit || b.Grade.Fit)
                    _result.Notes.Add($"Backside layer '{b.Name}': only its thickness is fit in FS Studio (its other fit parameters are fixed).");
            }

            LayerFactory.RecalculateLayerIndices(M);
            ResolveCouplings();
            ModelSettings();
            MultiSample();
            return _result;
        }

        // ---- Layers -------------------------------------------------------------------------------------

        /// <summary>Builds the layer's material: the type's core material, then its mix, then its grade.</summary>
        private void Fill(LayerModel layer, FsRawLayer raw, int fsIndex)
        {
            _byFsIndex[fsIndex] = layer;
            string where = fsIndex < 0 ? $"B{-fsIndex}" : fsIndex.ToString(CultureInfo.InvariantCulture);

            IMaterialModel? core;
            int coupledTo = int.MinValue;
            if (raw.Kind == FsLayerType.Coupled)
            {
                coupledTo = raw.Parms.Count > 0 ? (int)Math.Round(raw.Parms[0].Value) : 1;
                core = new CoupledModel();
            }
            else
            {
                core = Core(raw, fsIndex);
            }

            if (core == null)
            {
                MarkMissing(layer, raw.Name);
                return;
            }

            IMaterialModel material = core;
            EMAConstituent? coupledConstituent = null;
            if (raw.MixLayer != 0 && core is EMAModel { IsInterfacialLayer: true })
            {
                _result.Notes.Add($"Layer '{raw.Name}': the extra mix on this interfacial layer is not supported and was left out.");
            }
            else if (raw.MixLayer != 0)
            {
                var ema = Mix(raw, core, fsIndex, out bool mixMissing);
                if (mixMissing) MarkMissing(layer, raw.MixLayer == 2 ? $"{raw.MixName} / {raw.MixName2}" : raw.MixName);
                coupledConstituent = core is CoupledModel ? ema.Params.Constituents[0] : null;
                material = ema;
            }

            GradedModel? graded = null;
            if (raw.GradeLayer != 0 && fsIndex != 0)
            {
                graded = Grade(raw, material, fsIndex);
                material = graded;
            }

            if (layer.MissingMaterial != null) return;   // MarkMissing left the placeholder
            layer.Material = material;

            if (coupledTo != int.MinValue)
            {
                if (coupledConstituent != null)
                    _couplings.Add(new Pending(layer, coupledTo,
                        t => { coupledConstituent.Material = null; coupledConstituent.CoupledLayerIndex = t; },
                        m => coupledConstituent.Material = m));
                else
                    _couplings.Add(new Pending(layer, coupledTo,
                        t => SetCore(layer, graded, new CoupledModel { TargetLayerIndex = t }),
                        m => SetCore(layer, graded, m)));
            }
        }

        private static void SetCore(LayerModel layer, GradedModel? graded, IMaterialModel m)
        {
            if (graded != null) graded.Inner = m;
            else layer.Material = m;
        }

        private void MarkMissing(LayerModel layer, string name)
        {
            layer.MissingMaterial ??= name;
            layer.LayerColor = MissingColor;
            layer.Material = Placeholder();
            if (!_result.MissingMaterials.Contains(name, StringComparer.OrdinalIgnoreCase)) _result.MissingMaterials.Add(name);
        }

        private static IMaterialModel Placeholder()
        {
            var p = new CauchyFsParameters();
            p.N633.Value = 1.5; p.Nslope.Value = 0; p.K633.Value = 0;
            return new CauchyFsModel(p);
        }

        /// <summary>The material for one FS-1 layer type, or null when its layer file is missing or the type has
        /// no FS Studio equivalent (noted).</summary>
        private IMaterialModel? Core(FsRawLayer L, int fsIndex)
        {
            var P = L.Parms;
            FsRawValue V(int j) => j < P.Count ? P[j] : default;
            void Bind(int j, Parameter p, double scale = 1)
            {
                Apply(p, V(j), scale);
                Register(ParmFitName(L, j, fsIndex), p);
            }

            switch (L.Kind)
            {
                case FsLayerType.Cauchy:
                case FsLayerType.CauchyUniaxial:
                {
                    var c = new CauchyFsParameters();
                    Bind(0, c.N633); Bind(1, c.Nslope); Bind(2, c.K633); Bind(3, c.Kslope);
                    var m = new CauchyFsModel(c);
                    return L.Kind == FsLayerType.Cauchy ? m : Uniaxial(m, L, 4, 5, fsIndex);
                }
                case FsLayerType.CauchyX:
                case FsLayerType.CauchyXUni:
                {
                    var c = new CauchyFsParameters { CauchyX = true };
                    Bind(0, c.N633); Bind(1, c.Nslope); Bind(2, c.Cn); Bind(3, c.Dn); Bind(4, c.K633); Bind(5, c.Kslope);
                    var m = new CauchyFsModel(c);
                    return L.Kind == FsLayerType.CauchyX ? m : Uniaxial(m, L, 6, 7, fsIndex);
                }
                case FsLayerType.CauchyW:
                {
                    // n = An + Bn/λ² + Cn/λ⁴ (λ in µm) and k = Ak·exp(Bk·(E − 1240/Ck)): FS Studio's Cauchy, with its
                    // band edge in eV instead of nm.
                    var c = new CauchyParameters();
                    Bind(0, c.A); Bind(1, c.B); Bind(2, c.C); Bind(3, c.kAmp); Bind(4, c.Exp);
                    c.Eg.Value = V(5).Value != 0 ? 1240.0 / V(5).Value : c.Eg.Value;
                    c.Eg.Fit = V(5).Fit;
                    Admit(c.Eg);
                    Register(ParmFitName(L, 5, fsIndex), c.Eg);
                    return new CauchyModel(c);
                }
                case FsLayerType.Sellmeier:
                    return Sellmeier(L, fsIndex);
                case FsLayerType.TaucLorentz:
                    return Oscillators(L, fsIndex, einf: 0, drude: null, tl: (1, 2, 3, 4));
                case FsLayerType.Drude:
                    if (Enumerable.Range(3, 5).Any(j => V(j).Value != 0 || V(j).Fit))
                        _result.Notes.Add($"Layer '{L.Name}': the Drude layer's polynomial terms (e2_A … e2_C) are not supported and were left out.");
                    return Oscillators(L, fsIndex, einf: 2, drude: (0, 1), tl: null);
                case FsLayerType.DrudeLorentz:
                    return Oscillators(L, fsIndex, einf: 2, drude: (0, 1), tl: null, (3, 4, 5), (6, 7, 8));
                case FsLayerType.MultiOsc:
                    return Oscillators(L, fsIndex, einf: 2, drude: (0, 1), tl: (3, 4, 5, 6), (7, 8, 9));
                case FsLayerType.Nk:
                case FsLayerType.NkFlex:
                    return NkNodes(L);
                case FsLayerType.Tabulated:
                    return LayerFile(L.Name, out _);
                case FsLayerType.TabUniaxial:
                    return TabUniaxial(L);
                case FsLayerType.Lib:
                    return Library(L);
                case FsLayerType.Interfacial when fsIndex > 0:
                {
                    // The layers directly below and above, mixed (AnalMod.cpp calcNK): bound to them once the stack is
                    // built (RecalculateLayerIndices). %Mix is the share of the layer above.
                    var mix = LayerFactory.CreateInterfacial();
                    var cs = mix.Params.Constituents;
                    Bind(0, cs[1].Fraction);
                    cs[0].Fraction.Value = 100 - cs[1].Fraction.Value;
                    if (fsIndex < _raw.Films.Count && _raw.Films[fsIndex].Thickness is { Value: 0, Fit: false })
                        _result.Notes.Add($"Layer '{L.Name}': the layer above it has zero thickness, where the FS-1 mixes with the ambient instead; FS Studio mixes with the layer above.");
                    return mix;
                }
                default:
                    if (_chosen != null && _chosen.ContainsKey(L.Name)) return LayerFile(L.Name, out _);   // the user's replacement
                    _result.Notes.Add($"Layer '{L.Name}': the FS-1 {TypeName(L.Kind)} layer type has no FS Studio equivalent; it is a red placeholder.");
                    return null;
            }
        }

        /// <summary>FS-1 n_z = n_xy + diff + diff_slope·[(1000/λ)² − (1000/633)²]; FS Studio's difference mode is
        /// n_z = n_xy + dA + dB/λ²(µm), so dA = diff − diff_slope·(1000/633)² and dB = diff_slope.</summary>
        private UniaxialModel Uniaxial(IMaterialModel xy, FsRawLayer L, int jDiff, int jSlope, int fsIndex)
        {
            const double W0Sq = (1000.0 / 633.0) * (1000.0 / 633.0);
            var u = new UniaxialModel(xy) { DifferenceMode = true };
            var d = jDiff < L.Parms.Count ? L.Parms[jDiff] : default;
            var s = jSlope < L.Parms.Count ? L.Parms[jSlope] : default;
            Apply(u.DiffB, s);
            Apply(u.DiffA, d);
            double shift = -s.Value * W0Sq;
            u.DiffA.Min += shift; u.DiffA.Max += shift; u.DiffA.Value += shift;
            Admit(u.DiffA);
            u.DiffC.Value = 0; u.DiffC.Fit = false;
            Register(ParmFitName(L, jDiff, fsIndex), u.DiffA);
            Register(ParmFitName(L, jSlope, fsIndex), u.DiffB);
            return u;
        }

        /// <summary>n² = 1 + Σ B·λ²/(λ² − C) (λ in µm). Each term is an undamped Lorentz pole: B·E0²/(E0² − E²)
        /// with E0 = 1.24/√C eV, i.e. FS Studio's Lorentz with Amp = B, En = E0 and Br = 0. A term with C = 0
        /// is a constant and joins Einf.</summary>
        private IMaterialModel Sellmeier(FsRawLayer L, int fsIndex)
        {
            var p = new OscillatorParameters();
            p.Background.Einf.Value = 1.0;
            for (int t = 0; t < 3; t++)
            {
                var b = 2 * t < L.Parms.Count ? L.Parms[2 * t] : default;
                var c = 2 * t + 1 < L.Parms.Count ? L.Parms[2 * t + 1] : default;
                if (b.Value == 0 && !b.Fit) continue;
                if (c.Value <= 0 && !c.Fit)
                {
                    if (c.Value == 0) p.Background.Einf.Value += b.Value;
                    else _result.Notes.Add($"Layer '{L.Name}': Sellmeier term {t + 1} has a negative C and was left out.");
                    continue;
                }

                var lo = new LorentzOscillator(0, 0, 0, enabled: true);
                Apply(lo.Amp, b);
                Register(ParmFitName(L, 2 * t, fsIndex), lo.Amp);
                lo.Br.Value = 0; lo.Br.Min = 0; lo.Br.Fit = false;
                lo.En.Value = c.Value > 0 ? 1.24 / Math.Sqrt(c.Value) : lo.En.Value;
                lo.En.Fit = c.Fit;
                if (c.Bounded && c.Min > 0 && c.Max > 0)
                {
                    lo.En.Min = 1.24 / Math.Sqrt(Math.Max(c.Min, c.Max));
                    lo.En.Max = 1.24 / Math.Sqrt(Math.Min(c.Min, c.Max));
                }
                Admit(lo.En);
                Register(ParmFitName(L, 2 * t + 1, fsIndex), lo.En);
                p.Oscillators.Add(lo);
            }
            Admit(p.Background.Einf);
            return new OscillatorModel(p);
        }

        /// <summary>The instrument's oscillator layers: e1_inf + Drude (wp, G) + Tauc-Lorentz (A, E0, C, Eg) +
        /// Lorentz terms A·E0²/(E0² − E² − iBE). FS-1's Drude and Lorentz forms are FS Studio's exactly; its
        /// Tauc-Lorentz with Eg = 0 is the Lorentz A·E0/(E0² − E² − iCE), i.e. FS Studio's Lorentz with Amp = A/E0.</summary>
        private IMaterialModel Oscillators(FsRawLayer L, int fsIndex, int einf, (int Wp, int G)? drude,
            (int A, int E0, int C, int Eg)? tl, params (int Amp, int En, int Br)[] lorentz)
        {
            var P = L.Parms;
            FsRawValue V(int j) => j < P.Count ? P[j] : default;
            void Bind(int j, Parameter p, double scale = 1)
            {
                Apply(p, V(j), scale);
                Register(ParmFitName(L, j, fsIndex), p);
            }
            bool Used(params int[] js) => js.Any(j => V(j).Fit) || V(js[0]).Value != 0;

            var o = new OscillatorParameters();
            Bind(einf, o.Background.Einf);

            if (drude is { } d && Used(d.Wp, d.G))
            {
                var dr = new DrudeOscillator(0, 0, enabled: true);
                Bind(d.Wp, dr.Ep); Bind(d.G, dr.Br);
                o.Oscillators.Add(dr);
            }

            if (tl is { } t && Used(t.A, t.E0, t.C, t.Eg))
            {
                // FS-1 clamps γ² = E0² − C²/2 at 0.001; FS Studio evaluates the exact formula there.
                if (V(t.E0).Value * V(t.E0).Value - V(t.C).Value * V(t.C).Value / 2 < 0.001 && V(t.Eg).Value != 0)
                    _result.Notes.Add($"Layer '{L.Name}': this Tauc-Lorentz oscillator is very broad (C > 1.41·E0). FS-1 approximates that case and " +
                                      "FS Studio uses the exact formula, so n and k differ from FS-1; refit the layer.");
                if (V(t.Eg).Value == 0 && !V(t.Eg).Fit)
                {
                    var lo = new LorentzOscillator(0, 0, 0, enabled: true);
                    double e0 = V(t.E0).Value;
                    Bind(t.A, lo.Amp, e0 != 0 ? 1.0 / e0 : 1.0);
                    Bind(t.E0, lo.En); Bind(t.C, lo.Br);
                    o.Oscillators.Add(lo);
                }
                else
                {
                    var osc = new TaucLorentzOscillator(0, 0, 0, 0, enabled: true);
                    Bind(t.A, osc.Amp); Bind(t.E0, osc.En); Bind(t.C, osc.Br); Bind(t.Eg, osc.Eg);
                    o.Oscillators.Add(osc);
                }
            }

            foreach (var l in lorentz)
            {
                if (!Used(l.Amp, l.En, l.Br)) continue;
                var lo = new LorentzOscillator(0, 0, 0, enabled: true);
                Bind(l.Amp, lo.Amp); Bind(l.En, lo.En); Bind(l.Br, lo.Br);
                o.Oscillators.Add(lo);
            }
            return new OscillatorModel(o);
        }

        /// <summary>n&amp;k nodes: n and k at a few wavelengths, linear in wavelength between them and extrapolated
        /// from the end segments. Tabulated densely (nodes included) so the table reproduces that exactly.</summary>
        private IMaterialModel NkNodes(FsRawLayer L)
        {
            int nw = L.Parms.Count / 2;
            double[] wl = L.NkWavelengths.Count >= nw && nw > 0 ? L.NkWavelengths.Take(nw).ToArray() : NominalLeds(nw);
            var nodes = Enumerable.Range(0, nw)
                .Select(i => (W: wl[i], N: L.Parms[i].Value, K: L.Parms[i + nw].Value))
                .OrderBy(x => x.W).ToArray();
            if (nodes.Length == 0) return Placeholder();

            var p = new TabulatedParameters { Units = "nm" };
            var grid = Enumerable.Range(0, 363).Select(i => 190.0 + 5 * i).Concat(nodes.Select(x => x.W)).Distinct().OrderBy(w => w);
            foreach (double w in grid)
            {
                if (nodes.Length == 1) { p.Wavelengths.Add(w); p.N.Add(nodes[0].N); p.K.Add(nodes[0].K); continue; }
                int lo = 0, hi = nodes.Length - 1;
                while (hi - lo > 1) { int mid = (lo + hi) / 2; if (nodes[mid].W > w) hi = mid; else lo = mid; }
                double f = (w - nodes[lo].W) / (nodes[hi].W - nodes[lo].W);
                p.Wavelengths.Add(w);
                p.N.Add(nodes[lo].N + f * (nodes[hi].N - nodes[lo].N));
                p.K.Add(nodes[lo].K + f * (nodes[hi].K - nodes[lo].K));
            }
            if (L.Parms.Any(x => x.Fit))
                _result.Notes.Add($"Layer '{L.Name}': n&k nodes imported as a fixed n,k table (fitting n&k nodes is not available in FS Studio yet).");
            return new TabulatedModel(p);
        }

        /// <summary>FS-1's nominal LED sets (AnalMod.cpp wvlSets) for n&amp;k nodes saved without their wavelengths.</summary>
        private static double[] NominalLeds(int n) => n switch
        {
            >= 8 => new[] { 368.1156, 444.1845, 526.2971, 594.6070, 656.4864, 733.3307, 853.5667, 947.9169 },
            >= 6 => new[] { 409.175446, 450.820648, 521.799316, 657.943481, 852.893311, 949.171143 },
            _ => new[] { 463.436157, 516.602234, 599.729126, 638.837646 },
        };

        private IMaterialModel? LayerFile(string name, out string? path)
        {
            path = FindLayerFile(name, _folder, _libraries, _chosen);
            if (path == null) return null;
            try
            {
                return MaterialFileLoader.Load(path).material;
            }
            catch
            {
                return null;
            }
        }

        private IMaterialModel? TabUniaxial(FsRawLayer L)
        {
            string? path = FindLayerFile(L.Name, _folder, _libraries, _chosen);
            if (path == null) return null;
            var o = new TabulatedParameters { Units = "nm" };
            var e = new TabulatedParameters { Units = "nm" };
            foreach (var line in FsDataParser.ReadLines(path).Skip(2))
            {
                var t = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN).ToArray();
                if (t.Length < 5 || t.Take(5).Any(double.IsNaN)) break;
                o.Wavelengths.Add(t[0]); o.N.Add(t[1]); o.K.Add(t[2]);
                e.Wavelengths.Add(t[0]); e.N.Add(t[3]); e.K.Add(t[4]);
            }
            return o.Wavelengths.Count < 2 ? null : new UniaxialModel(new TabulatedModel(o), new TabulatedModel(e));
        }

        private IMaterialModel? Library(FsRawLayer L)
        {
            string? path = FindLayerFile(L.Name, _folder, _libraries, _chosen);
            if (path == null) return null;
            var lib = FsLibLayer.Read(FsDataParser.ReadLines(path));
            var value = L.Parms.Count > 0 ? L.Parms[0] : new FsRawValue(false, lib?.DefaultValue ?? 0, 0, 0, 0);
            var table = lib?.Tabulate(value.Value);
            if (table == null)
            {
                _result.Notes.Add($"Layer '{L.Name}': this library layer's interpolation is not supported; it is a red placeholder.");
                return null;
            }
            _result.Notes.Add($"Layer '{L.Name}': library layer imported as fixed n,k at {lib!.ParmName} = {value.Value:0.###}" +
                              (value.Fit ? " (fitting it is not available in FS Studio yet)." : "."));
            return new TabulatedModel(table);
        }

        /// <summary>FS-1 mixing: Bruggeman of the layer with "Void" or a layer file at MixValue % of the mix material
        /// (MixLayer 1), or Maxwell-Garnett of the layer with two materials (MixLayer 2).</summary>
        private EMAModel Mix(FsRawLayer L, IMaterialModel core, int fsIndex, out bool missing)
        {
            missing = false;
            var p = new EMAParameters
            {
                Depolarization = 1.0 / 3.0,
                Depol = new Parameter("Depol", 1.0 / 3.0, false, 0.0, 1.0, 0),
            };
            var host = new EMAConstituent { Material = core, DisplayLabel = L.Name, Fraction = new Parameter("%Mat1", 100 - L.Mix.Value, false, 0, 100, 0, "%") };
            Admit(host.Fraction);
            p.Constituents.Add(host);
            p.Constituents.Add(Constituent(L.MixName, L.Mix, "%Mat2", ref missing));
            if (fsIndex >= 0) Register($"%{L.MixName}.{fsIndex}", p.Constituents[1].Fraction);

            if (L.MixLayer != 2) return new EMAModel(p) { Method = EMAMethod.Bruggeman };

            p.Constituents.Add(Constituent(L.MixName2, L.Mix2, "%Mat3", ref missing));
            host.Fraction.Value = 100 - L.Mix.Value - L.Mix2.Value;
            foreach (var c in p.Constituents) { c.Fraction.Fit = false; Admit(c.Fraction); }
            _result.Notes.Add($"Layer '{L.Name}': the three-material Maxwell-Garnett mix keeps its fractions fixed" +
                              (host.Fraction.Value < Math.Max(L.Mix.Value, L.Mix2.Value) ? "; FS Studio treats the largest fraction as the host, so the result differs from FS-1." : "."));
            return new EMAModel(p) { Method = EMAMethod.MaxwellGarnett };
        }

        private EMAConstituent Constituent(string name, FsRawValue v, string label, ref bool missing)
        {
            var c = new EMAConstituent { DisplayLabel = name, Fraction = new Parameter(label, 0, false, 0, 100, 0, "%") };
            Apply(c.Fraction, v);
            if (string.Equals(name, "Void", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(name) || name == "(none)")
            {
                c.IsVoid = true;
                c.DisplayLabel = "Void";
                return c;
            }
            var m = LayerFile(name, out _);
            if (m == null) missing = true;
            c.Material = m ?? Placeholder();
            return c;
        }

        /// <summary>FS-1 grading scales the index of 10 equal sublayers by 1 + (q/9 − ½)·G/100 (q = 0 at the bottom).
        /// FS Studio's linear grade with 10 slices scales slice j (j = 0 at the top) by 1 + (½ − (j + ½)/10)·G'/100,
        /// the same indices when G' = G·10/9: FS Studio states the full top-to-bottom change, FS-1 the change between
        /// the outermost sublayers' centres.</summary>
        private GradedModel Grade(FsRawLayer L, IMaterialModel inner, int fsIndex)
        {
            const double Scale = 10.0 / 9.0;
            var g = new GradedModel(inner) { Type = GradeType.Linear };
            g.Slices.Value = 10;
            Apply(g.Inhomogeneity, L.Grade, Scale);
            if (fsIndex > 0) Register($"%Grade.{fsIndex}", g.Inhomogeneity);
            if (L.Grade.Value != 0 || L.Grade.Fit)
                _result.Notes.Add($"Layer '{L.Name}': FS-1 %Grade {L.Grade.Value:0.###} is %Inhomog {L.Grade.Value * Scale:0.###} in FS Studio " +
                                  "(the same index profile; FS Studio states the full top-to-bottom change).");
            return g;
        }

        /// <summary>FS-1 "Layer #": 0 = substrate, k = film k, −k = backside layer k. The coupled layer reads its target
        /// wherever it sits (FS Studio computes the target first, as the FS-1 does). Like the FS-1's, it follows the
        /// target's mixed n,k, not its grade (a graded target gives its inner material's n,k).</summary>
        private void ResolveCouplings()
        {
            int Combined(int fs) => fs >= 0 ? fs : M.Layers.Count + (-fs - 1);
            foreach (var c in _couplings)
            {
                if (!_byFsIndex.TryGetValue(c.Target, out var target) || target == c.Layer)
                {
                    _result.Notes.Add($"Layer '{c.Layer.Name}' is coupled to layer {c.Target}, which does not exist; it is a placeholder.");
                    c.Copy(Placeholder());
                    continue;
                }
                c.Couple(Combined(c.Target));
            }
        }

        // ---- Model settings ----------------------------------------------------------------------------

        private void ModelSettings()
        {
            var raw = _raw;
            if (raw.IncludeBackside)
            {
                M.IncludeBacksideReflection = true;
                Apply(M.BacksidePercent, raw.BacksidePercent);
                Register("%BackRefl", M.BacksidePercent);
            }

            // Window birefringence: Δ += WinBiref·500/λ degrees - FS Studio's first delta-offset term.
            if (raw.WinBiref.Value != 0 || raw.WinBiref.Fit)
            {
                M.DeltaOffsetEnabled = true;
                Apply(M.DeltaOffset1, raw.WinBiref);
                Register("WinBiref", M.DeltaOffset1);
            }

            if (raw.UseAmbient)
                _result.Notes.Add($"The ambient index (n = {raw.NAmbient.Value:0.####}) is not supported; FS Studio models the ambient as air (n = 1).");
            if (raw.ThickVari.Value != 0 || raw.ThickVari.Fit)
                _result.Notes.Add("FS-1 thickness variation was not converted (FS Studio's thickness non-uniformity is set up differently).");
            if (raw.AngSpread.Value != 0 || raw.AngSpread.Fit)
                _result.Notes.Add($"FS-1 angle spread ({raw.AngSpread.Value:0.###}) was not converted.");
            if (raw.EnableSL != 0)
                _result.Notes.Add("FS-1 repeated (superlattice) layers were not converted; the layers appear once.");
            if (raw.FitPoi)
                _result.Notes.Add("The FS-1 plane-of-incidence fit was not converted.");
            // FS-1 (AnalMod.cpp calcmod): with it on, data carrying the front detector's reading is analyzed at
            // NomAngle + (FrontY - AlignY)/2, with the plane of incidence from AlignX. FS Studio has no such term.
            if (raw.UseAlignCorr)
                _result.Notes.Add("The FS-1 sample alignment correction (Samp. Align. Corr.) was not converted; FS Studio analyzes at the angle the data file gives.");
            if (raw.AnalMode == 1 || raw.AnalMode >= 3)
                _result.Notes.Add("This model was saved in an FS-1 in-situ analysis mode; only its layer stack was converted.");
            if (raw.WvlSelected != 0)
            {
                var off = Enumerable.Range(0, 8).Where(i => (raw.WvlSelected & (1 << i)) == 0).Select(i => (i + 1).ToString(CultureInfo.InvariantCulture)).ToList();
                if (off.Count > 0 && off.Count < 8)
                    _result.Notes.Add($"FS-1 left LED {string.Join(", ", off)} out of the fit; FS Studio fits every LED unless you exclude it.");
            }
        }

        /// <summary>Multi-sample (FS-1 analysis mode 2): one layer's thickness varies per sample (0 = the top film),
        /// plus up to four more parameters named by their FS-1 fit names.</summary>
        private void MultiSample()
        {
            var raw = _raw;
            if (raw.AnalMode != 2) return;
            int fs = raw.MsLayer == 0 ? raw.Films.Count : raw.MsLayer;
            if (_byFsIndex.TryGetValue(fs, out var layer) && fs != 0)
                layer.Thickness.IsMSA = true;
            foreach (var name in raw.MsParms)
            {
                if (_byFitName.TryGetValue(name, out var p)) p.IsMSA = true;
                else _result.Notes.Add($"Per-sample parameter '{name}' was not found in the converted model.");
            }
        }

        // ---- Parameters --------------------------------------------------------------------------------

        private void Register(string fitName, Parameter p) => _byFitName[fitName] = p;

        /// <summary>FS-1's fit name for parameter <paramref name="j"/> (AnalMod.cpp fit list): "name.i" for front
        /// layers (i counted from the substrate, less the backside count, as the instrument does), "name.Bi" behind.</summary>
        private string ParmFitName(FsRawLayer L, int j, int fsIndex)
        {
            string name;
            if (L.Kind is FsLayerType.Nk or FsLayerType.NkFlex)
            {
                int nw = Math.Max(1, L.Parms.Count / 2);
                double w = j % nw < L.NkWavelengths.Count ? L.NkWavelengths[j % nw] : 0;
                name = $"{(j < nw ? "n" : "k")}({w.ToString("0", CultureInfo.InvariantCulture)}nm)";
            }
            else
            {
                name = ParmNames.TryGetValue(L.Kind, out var names) && j < names.Length ? names[j] : $"P{j}";
            }
            return fsIndex >= 0 ? $"{name}.{fsIndex - _raw.NBotLayers}" : $"{name}.B{-fsIndex - _raw.NBotLayers}";
        }

        private static string TypeName(FsLayerType t) => t switch
        {
            FsLayerType.Interfacial => "Interfacial",
            FsLayerType.Pseudo => "Pseudo-substrate",
            FsLayerType.Fo => "Fractional Oscillator",
            _ => t.ToString(),
        };
    }

    /// <summary>The instrument's parameter names per layer type (WtApp.cpp LAYER::readFile); its fit names are
    /// "name.layer".</summary>
    internal static readonly Dictionary<FsLayerType, string[]> ParmNames = new()
    {
        [FsLayerType.Cauchy] = new[] { "n(633nm)", "n_slope", "k(633nm)", "k_slope" },
        [FsLayerType.CauchyUniaxial] = new[] { "n(633nm)", "n_slope", "k(633nm)", "k_slope", "diff_n(633nm)", "diff_n_slope" },
        [FsLayerType.CauchyX] = new[] { "n(633nm)", "Bn", "Cn", "Dn", "k(633nm)", "k_slope" },
        [FsLayerType.CauchyXUni] = new[] { "n(633nm)", "Bn", "Cn", "Dn", "k(633nm)", "k_slope", "diff_n(633nm)", "diff_n_slope" },
        [FsLayerType.CauchyW] = new[] { "An", "Bn", "Cn", "Ak", "Bk", "Ck" },
        [FsLayerType.Sellmeier] = new[] { "B1_", "C1_", "B2_", "C2_", "B3_", "C3_" },
        [FsLayerType.TaucLorentz] = new[] { "Einf", "A", "E0", "C", "Eg" },
        [FsLayerType.Drude] = new[] { "wp", "G", "e1_inf", "e2_A", "e1_B", "e2_B", "e1_C", "e2_C" },
        [FsLayerType.DrudeLorentz] = new[] { "wp", "G", "e1_inf", "Amp1", "En1", "Br1", "Amp2", "En2", "Br2" },
        [FsLayerType.MultiOsc] = new[] { "wp", "G", "Einf", "A", "E0", "C", "Eg", "Amp2", "En2", "Br2" },
        [FsLayerType.Coupled] = new[] { "Layer #" },
        [FsLayerType.Interfacial] = new[] { "%Mix" },
    };

    /// <summary>FS-1 value line → parameter: value, fit flag, limits and grid-search increment, scaled by
    /// <paramref name="scale"/>. Min = Max = 0 is unbounded on the instrument; the parameter then keeps its own
    /// limits. Either way the limits are widened to admit the value.</summary>
    private static void Apply(Parameter p, FsRawValue v, double scale = 1.0)
    {
        p.Value = v.Value * scale;
        p.Fit = v.Fit;
        p.Increment = 0;
        if (v.Bounded && v.Min != v.Max)
        {
            double a = v.Min * scale, b = v.Max * scale;
            p.Min = Math.Min(a, b);
            p.Max = Math.Max(a, b);
            if (v.Incr > 0) p.Increment = v.Incr * Math.Abs(scale);
        }
        Admit(p);
    }

    private static void Admit(Parameter p)
    {
        if (p.Value < p.Min) p.Min = p.Value - Math.Abs(p.Value);
        if (p.Value > p.Max) p.Max = p.Value + Math.Abs(p.Value);
    }
}
