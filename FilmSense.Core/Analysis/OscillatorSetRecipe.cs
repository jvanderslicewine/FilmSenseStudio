#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// One sampled range of the oscillator-set recipe. A range can be tied to the row's window (energies, eV):
/// <see cref="FromLo"/> (value ≥ window low + x), <see cref="ToTop"/> (value ≤ window top + x) and
/// <see cref="FromTop"/> (value ≥ window top + x) narrow [Lo, Hi] for that row. The network's scale is always the
/// full [Lo, Hi].
/// </summary>
internal sealed class OscRange
{
    public double Lo { get; set; }
    public double Hi { get; set; }
    public string Dist { get; set; } = "uniform";
    public double? FromLo { get; set; }
    public double? ToTop { get; set; }
    public double? FromTop { get; set; }

    [JsonIgnore] public bool IsLog => Dist == "log";

    /// <summary>The range left inside a window; Hi &lt; Lo when nothing is left.</summary>
    public (double Lo, double Hi) Within(double windowLo, double windowTop)
    {
        double lo = Lo, hi = Hi;
        if (FromLo is { } a) lo = Math.Max(lo, windowLo + a);
        if (FromTop is { } b) lo = Math.Max(lo, windowTop + b);
        if (ToTop is { } c) hi = Math.Min(hi, windowTop + c);
        return (lo, hi);
    }

    public static double Map(double u, double lo, double hi, bool log) => log ? lo * Math.Pow(hi / lo, u) : lo + u * (hi - lo);

    /// <summary>0..1 → the value over the full range (the network's output scale).</summary>
    public double Denormalize(double y) => Map(Math.Clamp(y, 0, 1), Lo, Hi, IsLog);

    public double Clamp(double v) => double.IsFinite(v) ? Math.Clamp(v, Math.Min(Lo, Hi), Math.Max(Lo, Hi)) : Lo;
}

/// <summary>A background pole: always on (onFrac 1) or optional.</summary>
internal sealed class OscPole
{
    public double OnFrac { get; set; } = 1;
    public OscRange Amp { get; set; }
    public OscRange En { get; set; }
}

/// <summary>One oscillator of a family: its kind, label prefix and ranges; optional when onFrac is under 1.</summary>
internal sealed class OscTerm
{
    public const string TaucLorentz = "taucLorentz", Gaussian = "gaussian", Lorentz = "lorentz", Drude = "drude";

    public string Type { get; set; }
    public string Prefix { get; set; }
    public double OnFrac { get; set; } = 1;
    public Dictionary<string, OscRange> Params { get; set; } = new();
    /// <summary>Tauc-Lorentz: rows whose ε₂ peak is higher are rejected.</summary>
    public double? Eps2PeakMax { get; set; }
    /// <summary>Drude: rows with Ep/√ε∞ above this are rejected.</summary>
    public double? ScreenedPlasmaMaxEv { get; set; }

    [JsonIgnore] public bool Optional => OnFrac < 1;
    [JsonIgnore] public string Switch => Optional ? Prefix + "_on" : null;

    /// <summary>The kind's parameters, in label order.</summary>
    public static string[] ParamNames(string type) => type switch
    {
        TaucLorentz => new[] { "Eg", "dEn", "Br", "Amp" },
        Gaussian or Lorentz => new[] { "En", "Br", "Amp" },
        Drude => new[] { "Ep", "Br" },
        _ => throw new ArgumentException($"Unknown oscillator kind '{type}'."),
    };
}

internal sealed class OscFilter
{
    public double NMin { get; set; }
    public double NMax { get; set; } = 99;
    public double KMax { get; set; } = 99;
}

internal sealed class OscFamily
{
    public string Description { get; set; }
    public OscRange Einf { get; set; }
    public OscPole UvPole { get; set; }
    public OscPole IrPole { get; set; }
    public List<OscTerm> Terms { get; set; } = new();
    public OscFilter Filter { get; set; } = new();
}

internal sealed class OscGrid
{
    public double LoEv { get; set; } = 0.6;
    public double HiEv { get; set; } = 6.5;
    public int Points { get; set; } = 256;

    public double Step => (HiEv - LoEv) / (Points - 1);
    public double[] Energies() => Enumerable.Range(0, Points).Select(j => LoEv + j * Step).ToArray();
}

internal sealed class OscWindow
{
    public double LedFrac { get; set; }
    public double[] LoEv { get; set; }
    public double[] HiEv { get; set; }
    public double MinWidthEv { get; set; }
}

/// <summary>
/// The oscillator-set network's recipe (Assets\ML\oscnet_recipes.json): the energy grid, how a row is seen (a
/// spectroscopic window or the 8 LEDs) and each family's oscillators with their ranges. The same file drives the
/// training-curve generator, the trainer's label scales (through FsPhysics) and the app's builder.
/// </summary>
internal sealed class OscillatorSetRecipe
{
    public int Version { get; set; }
    public OscGrid Grid { get; set; } = new();
    public double[] LedWavelengthsNm { get; set; } = Array.Empty<double>();
    public OscWindow Window { get; set; } = new();
    public Dictionary<string, JToken> Seen { get; set; } = new();
    public Dictionary<string, JToken> Constraints { get; set; } = new();
    public Dictionary<string, OscFamily> Families { get; set; } = new();

    public static string DefaultPath => Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, "Assets", "ML", "oscnet_recipes.json");

    public static OscillatorSetRecipe Load(string path = null) => Parse(File.ReadAllText(path ?? DefaultPath));

    public static OscillatorSetRecipe Parse(string json) => JsonConvert.DeserializeObject<OscillatorSetRecipe>(json);

    public double S(string key, double fallback) => Number(Seen, key, fallback);
    public double C(string key, double fallback) => Number(Constraints, key, fallback);

    private static double Number(Dictionary<string, JToken> d, string key, double fallback) =>
        d != null && d.TryGetValue(key, out var t) && t.Type is JTokenType.Float or JTokenType.Integer ? t.Value<double>() : fallback;
}

/// <summary>One label of a family: a value with its range, or a 0/1 switch; <see cref="Switch"/> names the switch that
/// turns the label's term on (null = always on).</summary>
internal sealed class OscLabel
{
    public string Name;
    public OscRange Range;
    public bool IsSwitch;
    public string Switch;
}

/// <summary>One generated training row.</summary>
internal sealed class OscRow
{
    public double[] Labels;
    public double WindowLo, WindowTop;
    public bool Led;
    /// <summary>ε₁ then ε₂ on the recipe grid.</summary>
    public float[] Eps;
    /// <summary>ε₁ then ε₂ at the LED energies (ascending).</summary>
    public float[] LedEps;
    public int Attempts;
}

/// <summary>
/// One family of the oscillator-set recipe: samples physically valid training rows, and builds the oscillator layer
/// for given label values (the sampler's own rows, the trainer's reconstructions and the network's answers in the app
/// all go through <see cref="Build"/>).
/// </summary>
internal sealed class OscillatorSetSampler
{
    public const double EvNm = 1239.84193;
    private const int MaxAttempts = 20000;

    private readonly OscillatorSetRecipe _recipe;
    private readonly OscFamily _fam;
    private readonly Dictionary<string, int> _index = new();
    private readonly List<OscLabel> _labels = new();

    public string Family { get; }
    public IReadOnlyList<OscLabel> Labels => _labels;
    public IReadOnlyList<OscTerm> Terms => _fam.Terms;
    public double[] GridEv { get; }
    /// <summary>The LED photon energies, ascending.</summary>
    public double[] LedEv { get; }

    public OscillatorSetSampler(OscillatorSetRecipe recipe, string family)
    {
        _recipe = recipe;
        Family = family;
        _fam = recipe.Families.TryGetValue(family, out var f) ? f : throw new ArgumentException($"No oscillator family '{family}'.");
        GridEv = recipe.Grid.Energies();
        LedEv = recipe.LedWavelengthsNm.Select(w => EvNm / w).OrderBy(e => e).ToArray();

        Add("Einf", _fam.Einf, null);
        if (_fam.UvPole is { } uv)
        {
            string sw = uv.OnFrac < 1 ? AddSwitch("UV_on") : null;
            Add("UVAmp", uv.Amp, sw);
            Add("UVEn", uv.En, sw);
        }
        if (_fam.IrPole is { } ir)
        {
            string sw = ir.OnFrac < 1 ? AddSwitch("IR_on") : null;
            Add("IRAmp", ir.Amp, sw);
        }
        foreach (var t in _fam.Terms)
        {
            string sw = t.Optional ? AddSwitch(t.Switch) : null;
            foreach (var p in OscTerm.ParamNames(t.Type))
                Add($"{t.Prefix}_{p}", t.Params.TryGetValue(p, out var r) ? r : throw new ArgumentException($"{family}.{t.Prefix}: no range for {p}."), sw);
        }
    }

    private void Add(string name, OscRange range, string sw)
    {
        _index[name] = _labels.Count;
        _labels.Add(new OscLabel { Name = name, Range = range, Switch = sw });
    }

    private string AddSwitch(string name)
    {
        _index[name] = _labels.Count;
        _labels.Add(new OscLabel { Name = name, IsSwitch = true });
        return name;
    }

    public int IndexOf(string name) => _index.TryGetValue(name, out int i) ? i : -1;

    private static bool On(IReadOnlyList<double> labels, int switchIndex) => switchIndex < 0 || labels[switchIndex] >= 0.5;

    private bool On(IReadOnlyList<double> labels, string sw) => sw == null || On(labels, IndexOf(sw));

    /// <summary>Whether a term is on for these labels (always, or by its switch).</summary>
    public bool TermOn(IReadOnlyList<double> labels, OscTerm t) => On(labels, t.Switch);

    // ------------------------------------------------------------------ building

    /// <summary>
    /// The oscillator layer for these label values (the family's order; a switch at 0.5 or more turns its term on).
    /// No checks: the sampler checks its own rows, and predictions go through <see cref="Sanitize"/> first.
    /// </summary>
    public OscillatorParameters Build(IReadOnlyList<double> labels)
    {
        var pars = new OscillatorParameters();
        var bg = pars.Background;
        bg.Einf.Value = labels[_index["Einf"]];
        bool uvOn = _fam.UvPole != null && On(labels, IndexOf("UV_on"));
        bg.UVAmp.Value = uvOn ? labels[_index["UVAmp"]] : 0;
        if (uvOn) bg.UVEn.Value = labels[_index["UVEn"]];
        bool irOn = _fam.IrPole != null && On(labels, IndexOf("IR_on"));
        bg.IRAmp.Value = irOn ? labels[_index["IRAmp"]] : 0;
        foreach (var t in _fam.Terms)
        {
            if (!TermOn(labels, t)) continue;
            double V(string p) => labels[_index[$"{t.Prefix}_{p}"]];
            OscillatorBase osc = t.Type switch
            {
                OscTerm.TaucLorentz => TaucLorentz(V("Amp"), V("Br"), V("Eg") + V("dEn"), V("Eg")),
                OscTerm.Gaussian => new GaussianOscillator(V("Amp"), V("Br"), V("En"), enabled: true),
                OscTerm.Lorentz => new LorentzOscillator(V("Amp"), V("Br"), V("En"), enabled: true),
                OscTerm.Drude => new DrudeOscillator(V("Ep"), V("Br"), enabled: true),
                _ => throw new ArgumentException($"Unknown oscillator kind '{t.Type}'."),
            };
            pars.Oscillators.Add(osc);
        }
        return pars;
    }

    private static TaucLorentzOscillator TaucLorentz(double amp, double br, double en, double eg)
    {
        var tl = new TaucLorentzOscillator(amp, br, en, eg, enabled: true);
        if (amp > tl.Amp.Max) tl.Amp.Max = 1.5 * amp;   // sharp crystalline-like edges need more than the editor's default limit
        return tl;
    }

    /// <summary>
    /// Makes arbitrary (predicted) label values safe to build: every value inside its range, a Tauc-Lorentz kept under
    /// critical damping, and the UV pole above the data (<paramref name="dataTopEv"/> + 0.3 eV). Returns a copy.
    /// </summary>
    public double[] Sanitize(IReadOnlyList<double> labels, double dataTopEv)
    {
        var p = labels.ToArray();
        for (int i = 0; i < p.Length; i++)
            p[i] = _labels[i].IsSwitch ? (p[i] >= 0.5 ? 1 : 0) : _labels[i].Range.Clamp(p[i]);
        foreach (var t in _fam.Terms.Where(t => t.Type == OscTerm.TaucLorentz))
        {
            int br = _index[$"{t.Prefix}_Br"];
            p[br] = Math.Min(p[br], 1.95 * (p[_index[$"{t.Prefix}_Eg"]] + p[_index[$"{t.Prefix}_dEn"]]));
        }
        if (_index.TryGetValue("UVEn", out int u)) p[u] = Math.Max(p[u], dataTopEv + 0.3);
        return p;
    }

    /// <summary>ε₁ and ε₂ of an oscillator layer at photon energy <paramref name="e"/> (eV).</summary>
    public static (double Eps1, double Eps2) Epsilon(OscillatorParameters p, double e)
    {
        double e1 = p.Background.DeltaEps1(e), e2 = 0;
        foreach (var o in p.Oscillators)
        {
            if (!o.Enabled) continue;
            var (a, b) = o.EvaluateEpsilon(e);
            e1 += a;
            e2 += b;
        }
        return (e1, e2);
    }

    // ------------------------------------------------------------------ sampling

    /// <summary>
    /// Training row <paramref name="row"/> of stream <paramref name="seed"/>: draws until every constraint, the
    /// family's n, k limits inside the window and the "seen" rules hold. The same (seed, row) always gives the same row.
    /// </summary>
    public OscRow Sample(ulong seed, long row)
    {
        var rng = new SplitMix(seed, (ulong)row);
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var r = TryRow(ref rng);
            if (r == null) continue;
            r.Attempts = attempt;
            return r;
        }
        throw new InvalidOperationException($"Oscillator family '{Family}': no valid row in {MaxAttempts} draws.");
    }

    private OscRow TryRow(ref SplitMix rng)
    {
        // how the row is seen
        bool led = rng.Next() < _recipe.Window.LedFrac;
        double wLo, wTop;
        double[] seen;
        int g0 = 0, g1 = GridEv.Length - 1;
        if (led)
        {
            (wLo, wTop, seen) = (LedEv[0], LedEv[^1], LedEv);
        }
        else
        {
            var w = _recipe.Window;
            g0 = NearestGrid(OscRange.Map(rng.Next(), w.LoEv[0], w.LoEv[1], false));
            g1 = NearestGrid(OscRange.Map(rng.Next(), w.HiEv[0], w.HiEv[1], false));
            (wLo, wTop) = (GridEv[g0], GridEv[g1]);
            if (wTop - wLo < w.MinWidthEv) return null;
            seen = GridEv.Skip(g0).Take(g1 - g0 + 1).ToArray();
        }

        // labels: every value drawn inside its (window-narrowed) range; a term switched off keeps its range's middle
        var p = new double[_labels.Count];
        for (int i = 0; i < p.Length; i++)
        {
            var l = _labels[i];
            if (l.IsSwitch)
            {
                p[i] = rng.Next() < OnFraction(l.Name) ? 1 : 0;
                continue;
            }
            double u = rng.Next();
            if (!On(p, l.Switch))
            {
                p[i] = l.Range.Denormalize(0.5);
                continue;
            }
            var (lo, hi) = l.Range.Within(wLo, wTop);
            if (!(hi > lo)) return null;
            p[i] = OscRange.Map(u, lo, hi, l.Range.IsLog);
        }

        if (!Constrain(p)) return null;

        var pars = Build(p);
        if (!Seen(p, pars, seen)) return null;

        // the curve on the whole grid; the family's n, k limits inside the window
        int g = GridEv.Length;
        var eps = new float[2 * g];
        var f = _fam.Filter;
        for (int j = 0; j < g; j++)
        {
            var (e1, e2) = Epsilon(pars, GridEv[j]);
            bool inside = led ? GridEv[j] >= wLo && GridEv[j] <= wTop : j >= g0 && j <= g1;
            if (inside)
            {
                if (!double.IsFinite(e1) || !double.IsFinite(e2) || e2 < 0) return null;
                double mod = Math.Sqrt(e1 * e1 + e2 * e2);
                double n = Math.Sqrt(Math.Max(0, (mod + e1) / 2)), k = Math.Sqrt(Math.Max(0, (mod - e1) / 2));
                if (n < f.NMin || n > f.NMax || k > f.KMax) return null;
            }
            eps[j] = Stored(e1);
            eps[g + j] = Stored(e2);
        }

        var ledEps = new float[2 * LedEv.Length];
        for (int j = 0; j < LedEv.Length; j++)
        {
            var (e1, e2) = Epsilon(pars, LedEv[j]);
            ledEps[j] = Stored(e1);
            ledEps[LedEv.Length + j] = Stored(e2);
        }

        return new OscRow { Labels = p, WindowLo = wLo, WindowTop = wTop, Led = led, Eps = eps, LedEps = ledEps };
    }

    /// <summary>Outside the window a pole can sit on a grid point: stored values are kept finite (they are never used).</summary>
    private static float Stored(double v) => double.IsFinite(v) ? (float)Math.Clamp(v, -1e6, 1e6) : 0f;

    private int NearestGrid(double e) =>
        Math.Clamp((int)Math.Round((e - _recipe.Grid.LoEv) / _recipe.Grid.Step), 0, GridEv.Length - 1);

    private double OnFraction(string sw) => sw switch
    {
        "UV_on" => _fam.UvPole.OnFrac,
        "IR_on" => _fam.IrPole.OnFrac,
        _ => _fam.Terms.First(t => t.Switch == sw).OnFrac,
    };

    /// <summary>The recipe's constraints on the drawn values; orders two bands of the same kind by energy.</summary>
    private bool Constrain(double[] p)
    {
        double V(OscTerm t, string name) => p[_index[$"{t.Prefix}_{name}"]];
        foreach (var t in _fam.Terms)
        {
            if (!TermOn(p, t)) continue;
            switch (t.Type)
            {
                case OscTerm.TaucLorentz:
                {
                    double en = V(t, "Eg") + V(t, "dEn");
                    if (en > _recipe.C("enMax", 10) || V(t, "Br") >= _recipe.C("brMaxOverEn", 1.9) * en) return false;
                    if (t.Eps2PeakMax is { } cap && Eps2Peak(TaucLorentz(V(t, "Amp"), V(t, "Br"), en, V(t, "Eg"))) > cap) return false;
                    break;
                }
                case OscTerm.Lorentz:
                    if (V(t, "Br") > _recipe.C("lorentzBrMaxOverEn", 1.5) * V(t, "En")) return false;
                    break;
                case OscTerm.Drude:
                    if (t.ScreenedPlasmaMaxEv is { } max && V(t, "Ep") / Math.Sqrt(p[_index["Einf"]]) > max) return false;
                    break;
            }
        }

        foreach (string kind in new[] { OscTerm.Gaussian, OscTerm.Lorentz })
        {
            var on = _fam.Terms.Where(t => t.Type == kind && TermOn(p, t)).ToList();
            if (on.Count < 2) continue;
            var bands = on.Select(t => (En: V(t, "En"), Br: V(t, "Br"), Amp: V(t, "Amp"))).OrderBy(b => b.En).ToList();
            for (int i = 1; i < bands.Count; i++)
            {
                double sep = bands[i].En - bands[i - 1].En;
                if (sep < _recipe.C("bandMinSepEv", 0.3)) return false;
                if (sep < _recipe.C("bandMinSepOverBr", 0.4) * Math.Max(bands[i].Br, bands[i - 1].Br)) return false;
            }
            for (int i = 0; i < on.Count; i++)
            {
                p[_index[$"{on[i].Prefix}_En"]] = bands[i].En;
                p[_index[$"{on[i].Prefix}_Br"]] = bands[i].Br;
                p[_index[$"{on[i].Prefix}_Amp"]] = bands[i].Amp;
            }
        }
        return true;
    }

    /// <summary>The Tauc-Lorentz ε₂ peak over 0.5–12 eV (a coarse grid is plenty for the cap).</summary>
    private static double Eps2Peak(OscillatorBase o)
    {
        double peak = 0;
        for (double e = 0.5; e <= 12; e += 0.05) peak = Math.Max(peak, o.EvaluateEpsilon(e).de2);
        return peak;
    }

    /// <summary>The "seen" rules: every term that is on shows in the points the row is given at.</summary>
    private bool Seen(double[] p, OscillatorParameters pars, double[] seen)
    {
        int m = seen.Length;
        var oscs = pars.Oscillators;
        var d1 = new double[oscs.Count][];
        var d2 = new double[oscs.Count][];
        var total = new double[m];
        for (int k = 0; k < oscs.Count; k++)
        {
            (d1[k], d2[k]) = (new double[m], new double[m]);
            oscs[k].EvaluateEpsilon(seen, d1[k], d2[k]);
            for (int j = 0; j < m; j++) total[j] += d2[k][j];
        }

        int osc = 0;
        foreach (var t in _fam.Terms)
        {
            if (!TermOn(p, t)) continue;
            var (e1, e2) = (d1[osc], d2[osc]);
            osc++;
            int top = 0;
            for (int j = 1; j < m; j++) if (e2[j] > e2[top]) top = j;
            double peak = e2[top], share = total[top] > 0 ? peak / total[top] : 0;
            switch (t.Type)
            {
                case OscTerm.TaucLorentz:
                    if (t.Params["Eg"].ToTop is > 0)
                    {
                        // the edge may sit above the window: then it must at least bend ε₁
                        if (peak < _recipe.S("tlMinEps2", 0.05) && e1.Max() - e1.Min() < _recipe.S("tlMinDeltaEps1", 0.1)) return false;
                    }
                    else if (peak < _recipe.S("tlMinEps2", 0.05) || share < _recipe.S("tlMinShare", 0.1)) return false;
                    break;
                case OscTerm.Gaussian:
                    if (peak < _recipe.S("bandMinEps2", 0.03) || share < _recipe.S("bandMinShare", 0.08)) return false;
                    break;
                case OscTerm.Lorentz:
                    if (peak < _recipe.S("lorentzMinEps2", 0.05) || share < _recipe.S("lorentzMinShare", 0.1)) return false;
                    break;
                case OscTerm.Drude:
                    if (e2[0] < _recipe.S("drudeMinEps2", 0.03) && Math.Abs(e1[0]) < _recipe.S("drudeMinEps1", 0.1)) return false;
                    break;
            }
        }

        var bg = pars.Background;
        if (bg.UVAmp.Value > 0)
        {
            double u2 = bg.UVEn.Value * bg.UVEn.Value;
            double bend = bg.UVAmp.Value / (u2 - seen[^1] * seen[^1]) - bg.UVAmp.Value / (u2 - seen[0] * seen[0]);
            if (Math.Abs(bend) < _recipe.S("uvPoleMinDelta", 0.03)) return false;
        }
        if (bg.IRAmp.Value > 0)
        {
            double bend = bg.IRAmp.Value / (seen[0] * seen[0]) - bg.IRAmp.Value / (seen[^1] * seen[^1]);
            if (Math.Abs(bend) < _recipe.S("irPoleMinDelta", 0.02)) return false;
        }
        return true;
    }

    /// <summary>SplitMix64 (Steele, Lea and Flood, 2014): a counter-based stream per (seed, row), so rows are independent
    /// of the order and the thread they are generated on.</summary>
    private struct SplitMix
    {
        private ulong _state;

        public SplitMix(ulong seed, ulong row)
        {
            _state = Mix(seed + 0x9E3779B97F4A7C15UL) ^ Mix(row * 0xD1B54A32D192ED03UL + 0x8CB92BA72F3D8DD7UL);
        }

        public double Next() => (Mix(_state += 0x9E3779B97F4A7C15UL) >> 11) * (1.0 / 9007199254740992.0);

        private static ulong Mix(ulong z)
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}

/// <summary>
/// The oscillator-set network's input: a dielectric function given at any energies (a spectrum, or a few LEDs) put on
/// the recipe grid. Per grid point inside the data's range: asinh(ε₁)/4, asinh(ε₂/0.1)/4 (both interpolated linearly
/// in energy between the data points), 1 (inside), and the distance to the nearest data point (eV, capped at 0.5, as
/// 0..1: 0 for a spectrum, a sawtooth between LEDs). Outside the data's range all four are 0. The trainer builds the
/// same four channels (oscnet.py).
/// </summary>
internal static class OscillatorNetInput
{
    public const int Channels = 4;
    public const double Eps2Scale = 0.1, Divide = 4.0, GapCapEv = 0.5;

    /// <param name="gridEv">The recipe grid.</param>
    /// <param name="nodeEv">The data's photon energies, ascending.</param>
    /// <returns>grid points × 4 values, point by point.</returns>
    public static float[] Build(double[] gridEv, double[] nodeEv, double[] eps1, double[] eps2)
    {
        int g = gridEv.Length, m = nodeEv.Length;
        var x = new float[g * Channels];
        if (m < 2) return x;
        int hi = 1;
        for (int j = 0; j < g; j++)
        {
            double e = gridEv[j];
            if (e < nodeEv[0] || e > nodeEv[m - 1]) continue;
            while (hi < m - 1 && nodeEv[hi] < e) hi++;
            int lo = hi - 1;
            double span = nodeEv[hi] - nodeEv[lo];
            double t = span > 0 ? (e - nodeEv[lo]) / span : 0;
            double e1 = eps1[lo] + t * (eps1[hi] - eps1[lo]);
            double e2 = Math.Max(0, eps2[lo] + t * (eps2[hi] - eps2[lo]));
            double gap = Math.Min(Math.Min(e - nodeEv[lo], nodeEv[hi] - e), GapCapEv) / GapCapEv;
            x[j * Channels] = (float)(Math.Asinh(e1) / Divide);
            x[j * Channels + 1] = (float)(Math.Asinh(e2 / Eps2Scale) / Divide);
            x[j * Channels + 2] = 1f;
            x[j * Channels + 3] = (float)gap;
        }
        return x;
    }
}
