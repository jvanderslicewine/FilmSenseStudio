#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Newtonsoft.Json.Linq;

namespace FilmSenseStudio.Services;

/// <summary>One candidate the v2 AI fit tried: a class at one of its top-K thicknesses, after the thickness scan and LM.</summary>
internal sealed class Fs8V2Candidate
{
    public string Class;
    public int Rank;                  // 1 = the expert's most likely thickness
    public double Probability;        // the expert's probability for that thickness bin
    public double ThicknessAi;        // the network's thickness (nm)
    public double ThicknessScan;      // after the 1-D thickness scan
    /// <summary>Two-layer stacks: ThicknessAi/ThicknessScan are the TOP layer, these the bottom; NaN for a single film.</summary>
    public double ThicknessAiBot = double.NaN, ThicknessScanBot = double.NaN;
    public int RankBot;               // the bottom thickness's rank in its top-K
    public bool IsStack => !double.IsNaN(ThicknessAiBot);
    /// <summary>Stacks: how the predicted under-layer compared with thermal SiO2 (and whether it was replaced by it).</summary>
    public string BottomNote;
    public double MseAi, MseScan, MseFit = double.NaN;   // N,C,S-only MSE (app RMSE) at each stage
    public double Score;              // MseFit (or MseScan) x occam_step^class level: the pick
    /// <summary>The native-oxide check (Si): built without the fixed 2 nm native oxide under the film.</summary>
    public bool NoNativeOxide;
    public ModelObject Model;
}

/// <summary>One ladder step: what was tried on top of the current model, and what LM made of it.</summary>
internal sealed class Fs8V2LadderStep
{
    public string Step;          // "Urbach tail (kAmp)", "Roughness", ...
    public string Seed;          // the starting value (and where it came from)
    public string Fitted;        // the value LM settled on
    public double MseBefore, MseAfter;
    public string Decision;      // "added", "rejected: under the 25 % gate", "removed (Occam)", "not eligible: ..."
}

/// <summary>One class's path: the AI's best base model for that class, then the ladder on top of it.</summary>
internal sealed class Fs8V2Path
{
    public string Class;
    public Fs8V2Candidate Base;
    /// <summary>The film sits on the bare substrate: the native-oxide check took the class's model without the oxide.</summary>
    public bool NoNativeOxide => Base?.NoNativeOxide == true;
    public ModelObject Final;
    public double MseBase, MseFinal, Score;
    /// <summary>The class's Occam level (single classes: experts' class_levels; stacks: layers + 2).</summary>
    public int Level;
    /// <summary>Why the fitted model is no longer this class (e.g. a "metal" with a dielectric's plasma energy); such a
    /// path is never the pick. Null = still the class.</summary>
    public string NotClass;
    public List<string> Trail = new();
    public List<Fs8V2LadderStep> Ladder = new();
}

/// <summary>The v2 AI fit result: the picked model, every candidate tried, and the complexity decisions.</summary>
internal sealed class Fs8V2Result
{
    public Fs8V2Candidate Best;
    public List<Fs8V2Candidate> Candidates = new();
    public Dictionary<string, Dictionary<string, double>> Predicted = new();   // class -> target -> physical value
    /// <summary>The router's class probabilities (all classes it was trained on), when the export carries one.
    /// Information only: the pick stays physics + Occam.</summary>
    public Dictionary<string, double> RouterProb = new();
    /// <summary>The substrate model this result came from.</summary>
    public string Substrate;
    /// <summary>The user's glass this result was fitted on (for the report); null = the AI's book values.</summary>
    public string SubstrateNote;
    /// <summary>Substrate detection (left-click AI fit): each substrate's pick and RMSE; empty when forced.</summary>
    public List<string> SubstrateTrail = new();
    /// <summary>The final model: the best base model plus the complexities the decision tree accepted.</summary>
    public ModelObject Final;
    public double MseBase, MseFinal;
    /// <summary>One line per complexity decision ("ADDED Non-uniformity 5.60 %: MSE 41.0 -> 7.5.").</summary>
    public List<string> Trail = new();
    /// <summary>The ladder as a table: every step tried, in order, with its decision.</summary>
    public List<Fs8V2LadderStep> Ladder = new();
    /// <summary>Every class's path (AI base -> ladder), best first; the pick is the first one.</summary>
    public List<Fs8V2Path> Paths = new();
    /// <summary>Metal-substrate detection: the film-on-bulk-metal candidates (cauchyOnMetal, tlOnMetal: the network's
    /// film optics and metal substrate) -- never the pick, the substrate is a guess -- and the best of them after LM
    /// with the substrate's optics free too. Null/empty when the export has no such stack.</summary>
    public List<Fs8V2Candidate> MetalSubstrateCandidates = new();
    public Fs8V2Candidate MetalSubstrate;

    /// <summary>The substrate key the complexity ladder used, when not <see cref="Substrate"/>: "metal" for the fit on the
    /// user's substrate (<see cref="Fs8V2InferenceService.RunOnSubstrate"/>).</summary>
    public string FitSubstrateKey;
    /// <summary>Each path's Occam level, when they are not the substrate exports' (the fit on the user's substrate).</summary>
    public Dictionary<string, int> Levels;

    /// <summary>The pick's films are opaque (single-pass transmission under 1e-3 at every LED, the training's rule): the
    /// light never reaches the substrate, so which substrate it is can't be told -- a thick metal on "glass" is a bulk
    /// metal surface (Cu oxide on Cu came out as a 100 nm metal on glass).</summary>
    public bool PickOpaque;
}

/// <summary>
/// FS-8 AI fit v2 (preview): the PHYSICS-trained experts exported by pytorch-fs8-workspace/export_v2_experts.py
/// (Assets\ML\fs8v2_experts_&lt;substrate&gt;.onnx + .json). Without a router the app runs every exported expert and picks
/// by physics:
///  1. BASE models, no complexities (a backside the network predicts stays on): each expert's top-K thicknesses and
///     its global thickness-scan minima, built with the TRAINING's own builder (<see cref="TrainingRecipeSampler.BuildModel"/>:
///     substrate, the FIXED 2 nm native oxide on Si, the film; stacks: both films), a thickness scan (2-D for a stack), a
///     short LM fit of the best few; each class's best on (RMSE + 1) x occam_step^class level is its base model.
///  2. COMPLEXITIES are earned, never on by default (DecideComplexities), on EVERY class's base model: the network's
///     predictions only GUIDE (which to try first, the seed); each eligible complexity is added and LM-fitted, kept only
///     when it cuts the RMSE by 25 % (roughness + grading together: 50 %) with its fitted value above the detection floor,
///     off its bounds and determined by the data; then an Occam pass removes any whose absence costs under 5 %, and a
///     Cauchy tries the D term (SiO2-like, 10 %) and the C term (20 %).
///  3. The PICK: a class the fit turned into something else is not eligible; the simplest class stands unless a more
///     complex one's RMSE + 1 is at least 35 % lower per level climbed. Then the second-layer and stack-order checks.
/// </summary>
internal static class Fs8V2InferenceService
{
    /// <summary>Substrate slug → its file in the bundled layers library (also the training generator's substrates).</summary>
    internal static readonly Dictionary<string, string> SubstrateMaterial = new()
    {
        ["si"] = @"Semiconductors\Si.txt",
        ["glass"] = @"Dielectrics\Glass.txt",
        ["sio2"] = @"Dielectrics\SiO2.txt",
    };

    /// <summary>The native oxide on Si in the AI fit's final models: Herzinger's, the matched set for the Herzinger Si
    /// substrate (thermal oxide: SiO2 (Thermal - Herzinger).txt). Training data so far used SiO2.txt (Palik fused
    /// silica, n 1.46 vs 1.73) for its fixed 2 nm; the fit absorbs that (~0.5 nm of film).</summary>
    internal const string NativeOxideMaterial = @"Dielectrics\SiO2 (Native - Herzinger).txt";

    /// <summary>A loaded export: the ONNX session and its sidecar. Every substrate's stay loaded (~70 MB in all) so the
    /// substrates can run concurrently; InferenceSession.Run is thread-safe.</summary>
    private sealed record Net(InferenceSession Session, JObject Meta);
    private static readonly Dictionary<string, Net> _nets = new();
    private static readonly object _lock = new();

    private static string AssetPath(string file) => Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, "Assets", "ML", file);

    /// <summary>The substrates a v2 model can exist for (detection tries the available ones).</summary>
    public static readonly string[] Substrates = { "si", "glass", "sio2" };

    public static bool IsAvailable(string substrate) => AssetFiles.Exists(AssetPath($"fs8v2_experts_{substrate}.onnx"));

    /// <summary>Two-layer stack experts (export_v2_stacks.py: Assets\ML\fs8v2_stacks_&lt;substrate&gt;.onnx + .json).</summary>
    public static bool StacksAvailable(string substrate) => AssetFiles.Exists(AssetPath($"fs8v2_stacks_{substrate}.onnx"));

    /// <summary>Off switch for the stack candidates (harness comparisons); on whenever a stack export exists.</summary>
    public static bool UseStacks = true;

    /// <summary>The native-oxide check (Si): every single film is also tried WITHOUT the fixed 2 nm native oxide (thickness
    /// scan, LM, its own ladder when its base fit is better), and that model is the class's when it fits 25 % better
    /// (RMSE + 1). An epitaxial film (SiGe) has no oxide under it, and between two n ~ 4 materials 2 nm of oxide is far
    /// from invisible (SiGe on Si: RMSE 2.7 without it, 8.4 with it). Off switch for harness comparisons.</summary>
    public static bool NativeOxideCheck = true;

    /// <summary>The native-oxide check's gate: the oxide-free path replaces its class's path when its RMSE + 1 is this much
    /// lower; its base fit must already be <see cref="NoOxideBaseGate"/> lower for it to get a ladder at all.</summary>
    private const double NoOxideGate = 0.25, NoOxideBaseGate = 0.10;

    /// <summary>How a trained LED with no measured LED near it (FS-1 data has no 368/594/732 nm) is fed to the network:
    /// Zero = N=C=S=D=0; Interpolate = linear in photon energy between the measured LEDs (extrapolated at the ends).</summary>
    public enum LedFill { Zero, Interpolate }
    public static LedFill MissingLedFill = LedFill.Interpolate;

    /// <summary>Off: non-FS-8 data is refused. Tested on the real FS-1 SiNx/SiO2 map (1.1 um stack) and FS-1 FTO/TiO2: with
    /// zeros OR interpolation the proposals are far off (0/19 stacks found, RMSE 100-450 vs 0.6-9 for the same points
    /// simulated at FS-8) -- fast fringes can't be guessed at 3 of 8 LEDs. FS-1 needs its own (or LED-dropout) training.</summary>
    public static bool AllowLedMapping;

    /// <summary>The measured channels (N, C, S, D at <paramref name="wls"/>) at the trained LEDs: the nearest measured LED
    /// within 15 nm as measured, otherwise filled per <paramref name="fill"/> (those wavelengths in <paramref name="filled"/>).</summary>
    private static double[][] MapToTrainedLeds(double[] wls, double[][] chans, double[] trained, LedFill fill, out List<double> filled)
    {
        const double Match = 15.0;
        filled = new List<double>();
        int[] order = Enumerable.Range(0, wls.Length).OrderBy(i => wls[i]).ToArray();
        var outs = chans.Select(_ => new double[trained.Length]).ToArray();
        for (int w = 0; w < trained.Length; w++)
        {
            int near = order.MinBy(i => Math.Abs(wls[i] - trained[w]));
            if (Math.Abs(wls[near] - trained[w]) <= Match)
            {
                for (int c = 0; c < chans.Length; c++) outs[c][w] = chans[c][near];
                continue;
            }
            filled.Add(trained[w]);
            if (fill == LedFill.Zero || wls.Length < 2) continue;
            // the two measured LEDs bracketing it (or the two nearest at an end), linear in E = 1/lambda
            int hi = Array.FindIndex(order, i => wls[i] > trained[w]);
            int a = hi == -1 ? order.Length - 2 : Math.Max(0, hi - 1);
            int i0 = order[a], i1 = order[a + 1];
            double t = (1 / trained[w] - 1 / wls[i0]) / (1 / wls[i1] - 1 / wls[i0]);
            for (int c = 0; c < chans.Length; c++)
                outs[c][w] = Math.Clamp(chans[c][i0] + t * (chans[c][i1] - chans[c][i0]), c == 3 ? 0 : -1, 1);
        }
        return outs;
    }

    private static Net Load(string name)
    {
        lock (_lock)
        {
            if (!_nets.TryGetValue(name, out var net))
            {
                _nets[name] = net = new Net(new InferenceSession(AssetFiles.ReadAllBytes(AssetPath(name + ".onnx"))), JObject.Parse(AssetFiles.ReadAllText(AssetPath(name + ".json"))));
                CheckRecipe(name, net.Meta);
            }
            return net;
        }
    }

    /// <summary>Logs where an export was trained on other film ranges than the recipe's (or another recipe_version): the
    /// builder clips the network's values to the recipe's (Sanitize), so a range changed for the next retrain would move
    /// the shipped experts' base models with no other sign.</summary>
    private static void CheckRecipe(string name, JObject meta)
    {
        try
        {
            var recipe = TrainingRecipe.Load();
            var issues = new List<string>();
            if (meta["recipe_version"]?.Value<int>() is int v && v != recipe.Version)
                issues.Add($"recipe_version {v}, the recipe's {recipe.Version}");
            if (meta["targets"] is JObject targets)
                foreach (var (cls, specs) in targets)
                    foreach (var t in specs as JArray ?? new JArray())
                    {
                        string n = t["name"]?.Value<string>();
                        if (n == null || FilmRange(recipe, cls, n) is not { IsFixed: false } r) continue;
                        double lo = t["lo"].Value<double>(), hi = t["hi"].Value<double>();
                        string dist = t["dist"]?.Value<string>() ?? "uniform";
                        double tol = 1e-6 * Math.Max(1, Math.Abs(r.Hi - r.Lo));
                        if (Math.Abs(lo - r.Lo) > tol || Math.Abs(hi - r.Hi) > tol || dist != r.Dist)
                            issues.Add($"{cls} {n}: trained {lo:G4}-{hi:G4} {dist}, recipe {r.Lo:G4}-{r.Hi:G4} {r.Dist}");
                    }
            if (issues.Count > 0) AppLog.Warn($"AI export {name} does not match the training recipe: {string.Join("; ", issues)}.");
        }
        catch (Exception ex) { AppLog.Warn($"AI export {name}: recipe check failed: {ex.Message}"); }
    }

    /// <summary>The recipe range a target's value is clipped to: a class parameter, or a stack layer's (top_/bot_/sub_);
    /// null for complexities and switches (not clipped).</summary>
    private static RecipeRange FilmRange(TrainingRecipe recipe, string cls, string name)
    {
        if (recipe.Classes.TryGetValue(cls, out var c)) return c.Params.GetValueOrDefault(name);
        if (!recipe.Stacks.TryGetValue(cls, out var st)) return null;
        foreach (var (prefix, layer) in new[] { ("top_", st.Top), ("bot_", st.Bottom), ("sub_", st.Bulk) })
            if (name.StartsWith(prefix, StringComparison.Ordinal) && layer?.Class is { } lc && recipe.Classes.TryGetValue(lc, out var lcls))
                return lcls.Params.GetValueOrDefault(name[prefix.Length..]);
        return null;
    }

    private static Net Experts(string substrate) => Load($"fs8v2_experts_{substrate}");
    private static Net Stacks(string substrate) => Load($"fs8v2_stacks_{substrate}");

    /// <summary>Films on a KNOWN substrate (export_v2_stacks.py --known-substrate: Assets\ML\fs8v2_knownsub_si.onnx +
    /// .json): one film (cauchyOnMetal, tlOnMetal) or two films (cauchyOnTLOnMetal, ...) on the substrate the user chose.
    /// The networks take its n, k at the LEDs as a second input, so they only propose the films.</summary>
    public static bool KnownSubstrateAvailable => UseKnownSubstrate && AssetFiles.Exists(AssetPath("fs8v2_knownsub_si.onnx"));

    /// <summary>Off switch for the substrate-known experts (harness comparisons); on whenever the export exists.</summary>
    public static bool UseKnownSubstrate = true;
    private static Net KnownSub() => Load("fs8v2_knownsub_si");

    /// <summary>Loads every available export ahead of the first AI fit (background, at startup): the first click then
    /// skips the model loads.</summary>
    public static void Preload()
    {
        foreach (var s in Substrates.Where(IsAvailable))
        {
            Experts(s);
            if (StacksAvailable(s)) Stacks(s);
        }
        if (KnownSubstrateAvailable) KnownSub();
    }

    /// <summary>Normalized network targets (sigmoid 0..1) to physical values, per the sidecar's spec (lo, hi, log).</summary>
    private static Dictionary<string, double> Decode(JArray specs, float[] y)
    {
        var phys = new Dictionary<string, double>();
        for (int j = 0; j < specs.Count; j++)
        {
            double lo = specs[j]["lo"].Value<double>(), hi = specs[j]["hi"].Value<double>();
            double u = Math.Clamp(y[j], 0.0, 1.0);
            string name = specs[j]["name"].Value<string>();
            phys[name] = name.EndsWith("_on", StringComparison.Ordinal) ? (u >= 0.5 ? 1 : 0)   // switches: TL_on, L2_on
                : specs[j]["dist"].Value<string>() == "log" && lo > 0
                ? Math.Exp(Math.Log(lo) + u * (Math.Log(hi) - Math.Log(lo)))
                : lo + u * (hi - lo);
        }
        return phys;
    }

    /// <summary>
    /// The network input for <paramref name="data"/> at the LEDs of <paramref name="meta"/>: (1, 8, 4), N, C, S as
    /// (raw+1)/2 and D as is, from the measured angle closest to the trained one (<paramref name="aIdx"/>). FS-8 data goes
    /// in as measured. Other LED sets (FS-1: 6 LEDs) are MAPPED onto the network's 8 inputs: a measured LED within 15 nm
    /// of a trained one fills that slot, the rest are filled per MissingLedFill. Only the network sees the mapped inputs
    /// -- every physics step (scan, LM, ladder) fits the REAL data at its own LEDs; the network only proposes.
    /// </summary>
    private static DenseTensor<float> NetworkInput(EllipsometryData data, JObject meta, Action<string> progress,
        out int aIdx, out bool hasDepol)
    {
        var wlsMeta = meta["wavelengths_nm"].ToObject<double[]>();
        int nWl = wlsMeta.Length;
        if (data?.Wavelengths == null || data.N.Count == 0 || data.C.Count == 0 || data.S.Count == 0)
            throw new InvalidOperationException("The AI fit needs measured N/C/S data (FS ellipsometer data).");
        double aoi = meta["aoi_deg"].Value<double>();
        int a = 0;
        for (int i = 1; i < data.AnglesOfIncidence.Count && i < data.N.Count; i++)
            if (Math.Abs(data.AnglesOfIncidence[i] - aoi) < Math.Abs(data.AnglesOfIncidence[a] - aoi)) a = i;
        aIdx = a;
        int nData = data.Wavelengths.Length;
        if (nData != nWl && !AllowLedMapping)
            throw new InvalidOperationException($"The AI model was trained on {nWl}-wavelength FS-8 data; this dataset has {nData} wavelengths (FS-1 data needs an FS-1 model).");
        hasDepol = data.Depolarization != null && data.Depolarization.Count > a && data.Depolarization[a]?.Length == nData;
        var chans = new[] { data.N[a], data.C[a], data.S[a], hasDepol ? data.Depolarization[a] : new double[nData] };
        var mapped = MapToTrainedLeds(data.Wavelengths, chans, wlsMeta, MissingLedFill, out var filled);
        if (filled.Count > 0)
            progress?.Invoke($"{nData}-LED data: the AI's {string.Join(", ", filled.Select(w => $"{w:0}"))} nm inputs are " +
                             (MissingLedFill == LedFill.Zero ? "zero" : "interpolated") + "; the fit uses the measured LEDs.");
        var input = new DenseTensor<float>(new[] { 1, nWl, 4 });
        for (int w = 0; w < nWl; w++)
        {
            input[0, w, 0] = (float)((mapped[0][w] + 1.0) / 2.0);
            input[0, w, 1] = (float)((mapped[1][w] + 1.0) / 2.0);
            input[0, w, 2] = (float)((mapped[2][w] + 1.0) / 2.0);
            input[0, w, 3] = (float)Math.Clamp(mapped[3][w], 0.0, 1.0);
        }
        if (!hasDepol) progress?.Invoke("No depolarization in this data: the AI sees D = 0.");
        return input;
    }

    /// <summary>The classes this substrate's export covers (e.g. cauchy, taucLorentz).</summary>
    public static string[] Classes(string substrate)
    {
        var meta = Experts(substrate).Meta;
        return meta["classes"].ToObject<string[]>();
    }

    /// <summary>
    /// Runs the experts, builds and scores every candidate, LM-fits the best ones. Fails (with a reason) on data that
    /// is not FS-8-shaped. <paramref name="progress"/> gets short status lines. <paramref name="substrateOverride"/>: the
    /// user's own material for this substrate, its optical constants fixed; the network still proposes (it was trained on
    /// the book values), and every physics step fits on the user's.
    /// </summary>
    public static Fs8V2Result Run(EllipsometryData data, string substrate, int lmIterations = 25, int lmCandidates = 6,
        Action<string> progress = null, CancellationToken ct = default, (IMaterialModel Material, string Label)? substrateOverride = null)
    {
        var meta = Experts(substrate).Meta;
        int nWl = meta["wavelengths_nm"].ToObject<double[]>().Length;
        double aoi = meta["aoi_deg"].Value<double>();
        var input = NetworkInput(data, meta, progress, out int aIdx, out bool hasDepol);

        Dictionary<string, float[]> outs;

        using (var results = Experts(substrate).Session.Run(new[] { NamedOnnxValue.CreateFromTensor("ncsd01", input) }))

            outs = results.ToDictionary(r => r.Name, r => r.AsEnumerable<float>().ToArray());

        // the training's own builder for this substrate (same substrate/oxide files, same recipe); a missing library file
        // throws (silently a default Cauchy, it would give confidently wrong results)
        var recipe = TrainingRecipe.Load();
        string layersDir = Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, "layers");
        var (subMat, subLabel) = substrateOverride ?? TrainingRecipe.LoadLibraryFile(layersDir, SubstrateMaterial[substrate]);
        var (oxide, _) = TrainingRecipe.LoadLibraryFile(layersDir, NativeOxideMaterial);
        var floor = meta["complexity_floor"]?.ToObject<Dictionary<string, double>>() ?? new();
        var complexityNames = meta["complexities"].ToObject<string[]>();
        double occam = meta["occam_step"]?.Value<double>() ?? 1.2;

        var result = new Fs8V2Result { Substrate = substrate };
        if (outs.TryGetValue("router_prob", out var rp) && meta["router_classes"] is JArray rc && rc.Count == rp.Length)
        {
            for (int i = 0; i < rp.Length; i++) result.RouterProb[rc[i].Value<string>()] = rp[i];
            var top = result.RouterProb.MaxBy(kv => kv.Value);
            progress?.Invoke($"router: {top.Key} ({top.Value:P0})");
        }
        var candidates = new List<Fs8V2Candidate>();
        foreach (var cls in meta["classes"].ToObject<string[]>())
        {
            ct.ThrowIfCancellationRequested();
            var sampler = new TrainingRecipeSampler(recipe, cls, substrate, data.Wavelengths,
                LayerFactory.CreateSubstrate(subMat, subLabel ?? substrate), oxide);
            var phys = Decode((JArray)meta["targets"][cls], outs[$"params_{cls}"]);
            result.Predicted[cls] = phys;

            var labels = meta["labels"][cls].ToObject<string[]>().ToDictionary(n => n, n => phys[n]);
            // BASE model: no complexities (the predictions are evidence for DecideComplexities, not settings) -- except
            // backside: a property of the transparent substrate, on whenever the network predicts it at or above the
            // recipe's offBelow (under it the builder leaves it off), at 100 %; Occam still tests removing it
            var complexities = complexityNames.ToDictionary(n => n, n => 0.0);
            if (phys.TryGetValue("backsidePct", out var bs) && complexities.ContainsKey("backsidePct")
                && !(recipe.Nuisance.TryGetValue("backsidePct", out var bsr) ? bsr.IsOff(bs) : bs <= 0))
                complexities["backsidePct"] = BacksideOnPct;

            // the native-oxide check: the same network answer built without the oxide too, with its own global thickness
            // scan (SiGe on Si: the right 54 nm came from that scan); a class trained without one (siGe) has none to remove
            var variants = new List<(TrainingRecipeSampler Sampler, bool Bare)> { (sampler, false) };
            if (NativeOxideCheck && substrate == "si" && recipe.Classes[cls].NativeOxide)
                variants.Add((new TrainingRecipeSampler(recipe, cls, substrate, data.Wavelengths,
                    LayerFactory.CreateSubstrate(subMat, subLabel ?? substrate), null), true));
            float[] dk = outs[$"thick_topk_{cls}"], pk = outs[$"thick_topk_prob_{cls}"];
            var th = recipe.Classes[cls].Thickness ?? recipe.Thickness;
            double dMax = Math.Max(th.UniHi, th.LogHi);
            foreach (var (vs, bare) in variants)
            {
                ModelObject Build(double d)
                {
                    var model = vs.BuildModel(labels, d, complexities);
                    PrepareForApp(model, cls);
                    return model;
                }
                void Add(double d, int rank, double prob)
                {
                    var model = Build(d);
                    candidates.Add(new Fs8V2Candidate
                    {
                        Class = cls, Rank = rank, Probability = prob, ThicknessAi = d, Model = model, NoNativeOxide = bare,
                        MseAi = NcsMse(data, model),
                    });
                }
                for (int r = 0; r < dk.Length; r++) Add(dk[r], r + 1, pk[r]);

                // Global thickness scan with the network's optical constants: the deepest minima over the whole range that
                // are not already near a top-K thickness become candidates too (thick films can be off by more than 15 %).
                foreach (var d in GlobalMinima(data, Build(dk[0]), 1.0, dMax, 4))
                    if (!dk.Any(x => Math.Abs(x - d) <= 0.10 * Math.Max(x, d))) Add(d, 0, 0);
            }
        }

        // two-layer stacks (Si): every stack expert's top-K x top-K thickness pairs, built with the training's own stack
        // builder (Si / native oxide / bottom / top). A stack's class level is its two layers' levels + 2 (export), so
        // the escalation below makes it beat a single film clearly: cauchyOnTL vs Cauchy is three levels (73 %).
        var stackLevels = new Dictionary<string, int>();
        if (UseStacks && StacksAvailable(substrate))
        {
            var stackMeta = Stacks(substrate).Meta;
            if (Math.Abs(stackMeta["aoi_deg"].Value<double>() - aoi) > 0.01 || stackMeta["wavelengths_nm"].ToObject<double[]>().Length != nWl)
                throw new InvalidDataException("The stack export's AOI/wavelengths differ from the single-film export's.");
            Dictionary<string, float[]> so;
            using (var results = Stacks(substrate).Session.Run(new[] { NamedOnnxValue.CreateFromTensor("ncsd01", input) }))
                so = results.ToDictionary(r => r.Name, r => r.AsEnumerable<float>().ToArray());
            var substrateLayer = LayerFactory.CreateSubstrate(subMat, subLabel ?? substrate);
            foreach (var st in stackMeta["stacks"].ToObject<string[]>())
            {
                ct.ThrowIfCancellationRequested();
                if (!recipe.Stacks.TryGetValue(st, out var rs)) continue;
                // film on a bulk-metal substrate (cauchyOnMetal, tlOnMetal): detection only -- the network's metal is a guess
                // (one measurement has little sensitivity to it), so these are never the pick; when they fit clearly
                // better the app asks the user for the substrate (MetalSubstrateSuspect, RunOnSubstrate)
                if (rs.Bottom.AsSubstrate)
                {
                    var ms = new TrainingStackSampler(recipe, st, substrate, data.Wavelengths, substrateLayer, oxide, layersDir);
                    var mphys = Decode((JArray)stackMeta["targets"][st], so[$"params_{st}"]);
                    result.Predicted[st] = mphys;
                    var mlabels = stackMeta["labels"][st].ToObject<string[]>().ToDictionary(n => n, n => mphys[n]);
                    var mcx = stackMeta["complexities"][st].ToObject<string[]>().ToDictionary(n => n, n => 0.0);
                    mlabels["Thickness_bot"] = 0;
                    ModelObject AtD(double d)
                    {
                        mlabels["Thickness_top"] = d;
                        var m = ms.BuildModel(mlabels, mcx);
                        PrepareFilmOnSubstrate(m, rs, substrateFree: true);
                        return m;
                    }
                    float[] mt = so[$"thick_topk_top_{st}"], mp = so[$"thick_topk_prob_top_{st}"];
                    for (int a = 0; a < mt.Length; a++)
                    {
                        var m = AtD(mt[a]);
                        result.MetalSubstrateCandidates.Add(new Fs8V2Candidate
                            { Class = st, Rank = a + 1, Probability = mp[a], ThicknessAi = mt[a], Model = m, MseAi = NcsMse(data, m) });
                    }
                    foreach (var d in GlobalMinima(data, AtD(mt[0]), 1.0, TopDMax(rs, recipe), 4))
                    {
                        if (mt.Any(x => Math.Abs(x - d) <= 0.10 * Math.Max(x, d))) continue;
                        var m = AtD(d);
                        result.MetalSubstrateCandidates.Add(new Fs8V2Candidate { Class = st, Rank = 0, ThicknessAi = d, Model = m, MseAi = NcsMse(data, m) });
                    }
                    continue;
                }
                stackLevels[st] = stackMeta["class_levels"]?[st]?.Value<int>() ?? 2;
                var sampler = new TrainingStackSampler(recipe, st, substrate, data.Wavelengths, substrateLayer, oxide, layersDir);
                var phys = Decode((JArray)stackMeta["targets"][st], so[$"params_{st}"]);
                result.Predicted[st] = phys;
                var labels = stackMeta["labels"][st].ToObject<string[]>().ToDictionary(n => n, n => phys[n]);
                var complexities = stackMeta["complexities"][st].ToObject<string[]>().ToDictionary(n => n, n => 0.0);
                float[] dt = so[$"thick_topk_top_{st}"], pt = so[$"thick_topk_prob_top_{st}"];
                float[] db = so[$"thick_topk_bot_{st}"], pb = so[$"thick_topk_prob_bot_{st}"];
                // the under-layer's optics stay fixed: when the predicted ones are thermal SiO2's (the network models an
                // oxide under-layer as a Tauc-Lorentz/Cauchy), the library SiO2 is used instead (user rule)
                // (very close: replaced; SiO2-like: both are tried with the same thickness pairs, the fit decides)
                var bottoms = new List<(IMaterialModel Sio2, string Note)> { (null, null) };
                if (rs.Bottom.Class != null)
                {
                    labels["Thickness_top"] = dt[0];
                    labels["Thickness_bot"] = db[0];
                    var botMat = StackLayers(sampler.BuildModel(labels, complexities)).Bottom.Material;
                    var (sio2, match, note) = MatchThermalSio2(botMat, data.Wavelengths, layersDir);
                    bottoms = match switch
                    {
                        Sio2Match.Same => new() { (sio2, note) },
                        Sio2Match.Like => new() { (null, note + " This path: the predicted optics."), (sio2, note + " This path: the library SiO2.") },
                        _ => new() { (null, note) },
                    };
                }
                foreach (var (bottomSio2, bottomNote) in bottoms)
                    for (int a = 0; a < dt.Length; a++)
                        for (int b = 0; b < db.Length; b++)
                        {
                            labels["Thickness_top"] = dt[a];
                            labels["Thickness_bot"] = db[b];
                            var model = sampler.BuildModel(labels, complexities);
                            if (bottomSio2 != null) StackLayers(model).Bottom.Material = bottomSio2.DeepClone<IMaterialModel>();
                            PrepareStackForApp(model, rs);
                            if (bottomSio2 != null) StackLayers(model).Bottom.Name = "SiO2 thermal, library (bottom, AI v2)";
                            candidates.Add(new Fs8V2Candidate
                            {
                                Class = st, Rank = a + 1, RankBot = b + 1, Probability = pt[a] * pb[b],
                                ThicknessAi = dt[a], ThicknessAiBot = db[b], Model = model, MseAi = NcsMse(data, model),
                                BottomNote = bottomNote,
                            });
                        }
            }
        }

        // thickness scan around each candidate: the fringe phase (5 % of 1500 nm is 75 nm); 2-D for a stack
        progress?.Invoke($"Scanning thickness for {candidates.Count} candidates...");
        Parallel.ForEach(candidates, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) },
            c =>
            {
                if (c.IsStack) ScanStack(data, c);
                else ScanThickness(data, c);
            });

        // (MSE + floor) x step^level: near-perfect fits of two classes (both MSE ~ 0) go to the simpler one
        const double ScoreFloor = 1.0;
        foreach (var c in candidates) c.Score = (c.MseScan + ScoreFloor) * Math.Pow(occam, Level(c.Class));
        // LM: the best few after the scan, the best of each class, and EVERY global-scan minimum (with the network's
        // optical constants a thick absorbing film's true thickness can scan poorly; refitting them at that thickness
        // is what tells), on clones; the native-oxide check's oxide-free candidates are chosen the same way among
        // themselves (their own best few), so the models with the oxide get exactly the fits they got without the check
        var toFit = candidates.GroupBy(c => c.NoNativeOxide).SelectMany(v => v.OrderBy(c => c.Score).Take(lmCandidates)
                .Concat(v.GroupBy(c => c.Class).Select(g => g.OrderBy(c => c.Score).First()))
                .Concat(v.Where(c => c.Rank == 0)))
            .Distinct().ToList();
        progress?.Invoke($"LM-fitting the best {toFit.Count} candidates...");
        Parallel.ForEach(toFit, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) },
            c =>
            {
                var fitted = c.Model.DeepClone<ModelObject>();      // LM on a copy: keep it only if it is better
                new Optimize(data, fitted, maxIter: lmIterations).RunFit(gridSearchStart: false);
                c.MseFit = NcsMse(data, fitted);
                if (c.MseFit < c.MseScan) c.Model = fitted;
                c.Score = (Math.Min(c.MseScan, c.MseFit) + ScoreFloor) * Math.Pow(occam, Level(c.Class));
            });

        result.Candidates = candidates.OrderBy(c => c.Score).ThenBy(c => Level(c.Class)).ToList();
        result.Best = result.Candidates[0];

        // complexities: earned by LM, guided by the network's predictions -- on EVERY class's best base model, because a
        // class can lose on its base fit and win once its complexities are in (Cauchy + Urbach tail + roughness vs a
        // plain Tauc-Lorentz); the pick is made after the ladders, same score
        progress?.Invoke("Checking complexities (Urbach tail, non-uniformity, roughness, grading, backside) per class...");
        var depol = hasDepol ? data.Depolarization[aIdx] : null;
        // the native-oxide check: a class's oxide-free model gets its own ladder only when its base fit is already
        // clearly better than with the oxide (on a low-index film the two fit alike: the film takes up the oxide)
        var paths = result.Candidates.GroupBy(c => (c.Class, c.NoNativeOxide)).Select(g => new Fs8V2Path { Class = g.Key.Class, Base = g.First() })
            .ToList();
        paths.RemoveAll(p => p.NoNativeOxide && paths.FirstOrDefault(q => q.Class == p.Class && !q.NoNativeOxide) is { } ox
                             && !(p.Base.Score <= (1 - NoOxideBaseGate) * ox.Base.Score));
        Parallel.ForEach(paths, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) },
            p =>
            {
                // grading goes on the film, or a stack's TOP layer when that is its grade layer: grading the under-layer
                // would change its optical constants, which stay fixed (user rule)
                string grade = !p.Base.IsStack || recipe.Stacks[p.Class].GradeLayer == "top" ? "top" : null;
                if (p.Base.BottomNote != null) p.Trail.Add(p.Base.BottomNote);
                (p.Final, p.MseBase, p.MseFinal) = DecideComplexities(data, p.Base.Model, result.Predicted[p.Class], floor,
                    substrate, depol, lmIterations, p.Trail, p.Ladder, ct, grade);
                p.Score = (p.MseFinal + ScoreFloor) * Math.Pow(occam, Level(p.Class));
            });
        // a class must still BE that class after the fit (the app's bounds are wide): a "metal" that went soft or thick
        // is a flexible dielectric, not a metal -- it can't be picked however well it fits
        foreach (var p in paths)
            if ((p.Base.IsStack ? StackViolation(p.Class, p.Final, recipe) : IdentityViolation(p.Class, p.Final, recipe)) is { } why)
            {
                p.NotClass = why;
                p.Trail.Add($"Not a {p.Class} after the fit: {why} -- not eligible for the pick.");
            }
        // the native-oxide check: one path per class from here on -- the oxide-free one when it is still the class and
        // fits 25 % better (RMSE + 1), or when only it is still the class
        foreach (var bare in paths.Where(p => p.NoNativeOxide).ToList())
        {
            var ox = paths.First(p => p.Class == bare.Class && !p.NoNativeOxide);
            bool take = bare.NotClass == null
                        && (ox.NotClass != null || bare.MseFinal + ScoreFloor <= (1 - NoOxideGate) * (ox.MseFinal + ScoreFloor));
            var (keep, drop) = take ? (bare, ox) : (ox, bare);
            keep.Ladder.Add(new Fs8V2LadderStep
            {
                Step = "Native oxide (2 nm)", Seed = "without it", Fitted = $"{ThicknessText(bare.Final)} on bare Si",
                MseBefore = ox.MseFinal, MseAfter = bare.MseFinal,
                Decision = take ? (ox.NotClass != null ? "REMOVED (with it the film is not the class)" : $"REMOVED (RMSE + 1 {NoOxideGate:0%} lower without it)")
                    : bare.NotClass != null ? "rejected: without it the film is not the class" : $"rejected: under the {NoOxideGate:0%} gate",
            });
            keep.Trail.Add($"Native oxide? Without the 2 nm oxide: RMSE {bare.MseFinal:0.00} vs {ox.MseFinal:0.00} with it -- " +
                           (take ? "removed (the film is on bare Si)." : "kept."));
            paths.Remove(drop);
        }
        // escalation like the manual ladder: the simplest class (with its complexities) stands unless a more complex
        // class's final RMSE is at least 35 % lower PER LEVEL climbed (Cauchy -> metal, two levels: 58 %), on
        // RMSE + 1 (the noise floor: 0.0 vs 0.1 is a tie, not a 100 % win) -- user rule; a TL edge can mimic
        // grading/roughness, so the simpler class's FULL ladder -- complexities and C -- is what it has to beat
        const double EscalateGate = 0.35;
        var eligiblePaths = paths.Where(p => p.NotClass == null).ToList();
        if (eligiblePaths.Count == 0) eligiblePaths = paths;
        var byLevel = eligiblePaths.OrderBy(p => Level(p.Class)).ThenBy(p => p.MseFinal).ToList();
        var pick = byLevel[0];
        foreach (var p in byLevel.Skip(1))
        {
            int climb = Level(p.Class) - Level(pick.Class);
            if (climb > 0 && p.MseFinal + ScoreFloor <= Math.Pow(1 - EscalateGate, climb) * (pick.MseFinal + ScoreFloor)) pick = p;
        }
        // opaque Si only for the poor-fit sign: on glass / fused silica a poor single film is usually the backside or the
        // glass type, which the glass step handles (2L-09 SiO2 on Ti3O5 on B270: the sign took fused silica with a
        // free-under-layer stack at 20.9, and the B270 refit from the network's under-layer then ended at 54 vs 38.8)
        pick = SecondLayerStep(data, pick, eligiblePaths, candidates, recipe, poorFitSign: substrate == "si", Level,
            p => p.Score = (p.MseFinal + ScoreFloor) * Math.Pow(occam, Level(p.Class)), lmIterations, ct);
        // a metal film picked ON a dielectric: the dielectric may be the metal's own oxide ON TOP (2L-02 Sc oxide 5.9 nm on
        // ScN 18.1 nm: metal 12.6 nm on 15.0 nm thermal SiO2 at 0.16, the flipped order 6.3 nm on 19.9 nm at 0.21) --
        // there is no trained class for it, so the picked stack is flipped and refitted; an air-exposed metal film
        // carrying its oxide is the likelier sample, so the flipped order is taken when it fits about as well
        // (Si only: on fused silica a low-index film went to a 1.5 nm Cauchy on 1.6 nm "metal")
        if (substrate == "si" && pick.Base.IsStack && !ct.IsCancellationRequested && TryOxideOnMetal(data, pick, recipe, lmIterations, ct) is { } flipped)
        {
            const double FlipTolerance = 0.10;   // on RMSE + 1
            bool take = flipped.MseFinal + ScoreFloor <= (1 + FlipTolerance) * (pick.MseFinal + ScoreFloor);
            string line = $"Oxide on the metal? The {ClassName(pick.Class)} flipped (the dielectric on top of the metal film): " +
                          $"{ThicknessText(flipped.Final)}, RMSE {flipped.MseFinal:0.00} vs {pick.MseFinal:0.00} -- " +
                          (take ? $"taken (within {FlipTolerance:0%}: a metal film carries its oxide on top)." : "kept the stack as it was.");
            pick.Trail.Add(line);
            if (take)
            {
                flipped.Trail.AddRange(pick.Trail);
                flipped.Ladder.AddRange(pick.Ladder);
                // the flip refits without roughness: a roughness the stack's ladder kept is gone (a pair's other member stays)
                foreach (var s in KeptSteps(pick.Ladder).Where(s => s.Split(" + ").Contains(Label("roughnessNm"))))
                {
                    flipped.Ladder.Add(new Fs8V2LadderStep { Step = s, MseBefore = pick.MseFinal, MseAfter = flipped.MseFinal, Decision = "REMOVED (the flipped stack has no roughness)" });
                    foreach (var rest in s.Split(" + ").Where(x => x != Label("roughnessNm")))
                        flipped.Ladder.Add(new Fs8V2LadderStep { Step = rest, Decision = "ADDED (kept in the flipped stack)" });
                }
                flipped.Level = pick.Level;
                flipped.Score = (flipped.MseFinal + ScoreFloor) * Math.Pow(occam, Level(pick.Class));
                stackLevels[flipped.Class] = Level(pick.Class);
                paths.Add(flipped);
                pick = flipped;
            }
        }
        // metal-substrate detection: each film-on-metal candidate scanned, the best few LM-fitted to steady state with
        // the metal substrate's optics free (the network's guess at them only starts the fit)
        if (result.MetalSubstrateCandidates.Count > 0 && !ct.IsCancellationRequested)
        {
            progress?.Invoke("Checking for a metal substrate...");
            var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };
            var mc = result.MetalSubstrateCandidates;
            Parallel.ForEach(mc, po, c => ScanThickness(data, c));
            Parallel.ForEach(mc.OrderBy(c => c.MseScan).Take(lmCandidates).Concat(mc.GroupBy(c => c.Class).Select(g => g.OrderBy(c => c.MseScan).First())).Distinct(),
                po, c =>
                {
                    var fitted = c.Model.DeepClone<ModelObject>();
                    FitSteady(data, fitted, lmIterations, ct);
                    c.MseFit = NcsMse(data, fitted);
                    if (c.MseFit < c.MseScan) c.Model = fitted;
                });
            // the bulk metal is Drude + one Lorentz too: its second Lorentz as for a metal film (bulk Cu's interband
            // structure), on the best two -- detection only, the user then defines the substrate
            foreach (var c in mc.OrderBy(Fin).Take(2).ToList())
            {
                double f0 = Fin(c);
                var (m2, f2) = TrySecondLorentz(data, c.Model, f0, lmIterations, new List<string>(), new List<Fs8V2LadderStep>(), ct, substrate: true);
                if (f2 < f0) { c.Model = m2; c.MseFit = f2; }
            }
            result.MetalSubstrate = mc.OrderBy(Fin).First();
            pick.Trail.Add($"Metal substrate? Best film on a bulk metal (substrate optics free): {ClassName(result.MetalSubstrate.Class)} " +
                           $"{ThicknessText(result.MetalSubstrate.Model)}, RMSE {Fin(result.MetalSubstrate):0.00} vs this pick's {pick.MseFinal:0.00}.");
        }

        // Stack order: the same two films in the other order (Cauchy on Tauc-Lorentz vs Tauc-Lorentz on Cauchy). Each path
        // holds its under-layer's optics at the network's estimate, so which order fits better comes down to whose
        // estimate is less off -- a coin toss on a SiO2/SiNx stack. Both are refitted with the under-layer's optics free
        // too and the better order is picked (the pick keeps its model; a mirror taken goes on from its freed refit, which
        // must still be the stack -- the under-layer flow still applies to either).
        if (pick.Base.IsStack && OrderMirror(pick.Class) is { } mirrorCls
            && paths.FirstOrDefault(p => p.Class == mirrorCls && p != pick && p.NotClass == null) is { } mirror && !ct.IsCancellationRequested)
        {
            progress?.Invoke("Checking the stack order...");
            var (fp, _) = FreeUnderlayerFit(data, pick.Final, lmIterations, ct);
            var (fm, freed) = FreeUnderlayerFit(data, mirror.Final, lmIterations, ct);
            string broken = fm < fp ? StackViolation(mirror.Class, freed, recipe) : null;
            bool swap = fm < fp && broken == null;
            string line = $"Stack order (under-layer optics freed for the comparison): {ClassName(pick.Class)} RMSE {fp:0.00}, " +
                          $"{ClassName(mirror.Class)} {fm:0.00} -- " + (swap ? $"{ClassName(mirror.Class)} taken"
                              : broken != null ? $"kept (that refit is no longer a two-layer stack: {broken})" : "kept") + ".";
            pick.Trail.Add(line);
            if (swap)
            {
                mirror.Trail.Add(line);
                TakeFreedOrder(data, mirror, freed, fm, lmIterations, ct);
                mirror.Score = (mirror.MseFinal + ScoreFloor) * Math.Pow(occam, Level(mirror.Class));
                pick = mirror;
            }
        }

        foreach (var p in paths) p.Level = Level(p.Class);
        result.PickOpaque = SubstrateHidden(data, pick.Final);
        result.Paths =new[] { pick }.Concat(paths.Where(p => p != pick).OrderBy(p => p.Score)).ToList();
        result.Best = pick.Base;
        (result.Final, result.MseBase, result.MseFinal, result.Trail, result.Ladder) = (pick.Final, pick.MseBase, pick.MseFinal, pick.Trail, pick.Ladder);
        return result;

        int Level(string cls) => stackLevels.TryGetValue(cls, out var l) ? l : meta["class_levels"]?[cls]?.Value<int>() ?? 0;
    }

    /// <summary>
    /// "Second layer?" (<see cref="Run"/>, <see cref="RunOnSubstrate"/>): a picked single film that needs a LARGE index
    /// gradient or a THICK roughness layer is a sign of a second layer (user rules: SiO2 on Si3N4 came out as one Cauchy
    /// with -51 % grading, RMSE 2.8, beside the right stack at 0.78; HfO2 on SrTiO3 as a TL with 16 nm roughness) -- and,
    /// on an opaque substrate (<paramref name="poorFitSign"/>), so is a poor fit (RMSE &gt;= <see cref="PoorSingleFitFd"/>).
    /// Each stack is then refitted with its under-layer's optics free too (detection), and the best only has to clear ONE
    /// gate against the film, not the full Occam climb. Returns the pick: the stack when it cleared the gate (its
    /// under-layer's optics as refined there, fixed from then on), else <paramref name="pick"/>.
    /// </summary>
    private static Fs8V2Path SecondLayerStep(EllipsometryData data, Fs8V2Path pick, List<Fs8V2Path> eligiblePaths,
        List<Fs8V2Candidate> candidates, TrainingRecipe recipe, bool poorFitSign, Func<string, int> level,
        Action<Fs8V2Path> rescore, int lmIterations, CancellationToken ct)
    {
        var signs = SecondLayerSigns(pick);
        if (signs.Count == 0 && !pick.Base.IsStack && IsHighIndex(pick.Final)
            && (Film(pick.Final).Material is GradedModel { Inhomogeneity.Value: var gp } && Math.Abs(gp) >= LargeGradientPct
                || pick.Final.Layers.Any(l => l.Material is EMAModel { IsRoughness: true } && l.Thickness.Value > LargeRoughnessNm)))
            pick.Trail.Add($"Second layer? Not tested: a high-index film (n(633) > {HighIndexN633:0.00}) is often strongly graded " +
                           "and rough -- its grading/roughness is no sign of a second layer.");
        // ... unless another single film (at most one level up) fits as well WITHOUT such a sign: then the
        // grading/roughness is the picked class imitating that film, not a second layer (1L-31 HfO2: Cauchy with -16.8 % grading 0.36 beside a plain
        // Tauc-Lorentz at 0.34 went to a Cauchy-on-TL stack) -- that film is the pick
        if (signs.Count > 0
            && eligiblePaths.Where(p => !p.Base.IsStack && p != pick && p.MseFinal <= pick.MseFinal && SecondLayerSigns(p).Count == 0
                                        && level(p.Class) <= level(pick.Class) + 1)   // one level: a TCO's Drude imitating a nitride is no answer either
                .OrderBy(p => level(p.Class)).ThenBy(p => p.MseFinal).FirstOrDefault() is { } plain)
        {
            string why = $"Second layer? The {ClassName(pick.Class)} needs {string.Join(" and ", signs)}, but the " +
                         $"{ClassName(plain.Class)} fits as well without it (RMSE {plain.MseFinal:0.00} vs {pick.MseFinal:0.00}): " +
                         $"no sign of a second layer -- the {ClassName(plain.Class)} is the pick.";
            pick.Trail.Add(why);
            plain.Trail.Add(why);
            pick = plain;
            signs.Clear();
        }
        bool poorOnly = false;
        if (poorFitSign && !pick.Base.IsStack && pick.MseFinal >= PoorSingleFitFd)
        {
            poorOnly = signs.Count == 0;
            signs.Add($"RMSE {pick.MseFinal:0.0} (>= {PoorSingleFitFd:0}: no single film fits)");
        }
        if (signs.Count == 0) return pick;
        // DETECTION only: each stack is refitted with its under-layer's optics free too -- with them fixed at the
        // network's guess the right stack can't compete (SiO2 on Si3N4: 0.78 free, worse than 2.1 fixed). The pick
        // keeps the fixed-under-layer model; the user then defines the under-layer (prompt) or keeps the estimate.
        // starts: each stack's final model AND its three best scanned candidates -- the final went through the ladder
        // with the under-layer frozen and can sit in a poor minimum (HfO2 on SrTiO3: 3.4 from there, 0.44 fresh)
        var detect = eligiblePaths.Where(p => p.Base.IsStack)
            .SelectMany(p => candidates.Where(c => c.Class == p.Class).OrderBy(c => c.MseScan).Take(3)
                .Select(c => (Path: p, Start: c.Model)).Append((Path: p, Start: p.Final)))
            .AsParallel().WithCancellation(ct).Select(s =>
            {
                var m = s.Start.DeepClone<ModelObject>();
                if (recipe.Stacks[s.Path.Class].Bottom.Class is { } botCls) FitClassParams(StackLayers(m).Bottom, botCls);
                FitSteady(data, m, lmIterations, ct);
                double mse = NcsMse(data, m);
                // the free under-layer can take over and collapse the top (low-index film on fused silica: a 0.06 nm
                // "metal" on 8.9 nm Cauchy) -- still has to be a real stack
                if (StackViolation(s.Path.Class, m, recipe) != null) mse = double.MaxValue;
                return mse < s.Path.MseFinal ? (s.Path, Mse: mse, Model: m, Fresh: !ReferenceEquals(s.Start, s.Path.Final))
                    : (s.Path, Mse: s.Path.MseFinal, Model: s.Path.Final, Fresh: false);
            }).ToList();
        var best = detect.OrderBy(x => x.Mse).FirstOrDefault();
        var stack = best.Path;
        // gate on the RAW RMSE: with the +1 floor a 35 % cut is out of reach near the noise floor (HfO2 on Al2O3:
        // the right stack 0.54 vs the graded Cauchy 0.98 needed 0.29)
        double gate = poorOnly ? PoorFitGate : SecondLayerGate;
        bool replace = stack != null && best.Mse <= (1 - gate) * pick.MseFinal;
        var step = new Fs8V2LadderStep
        {
            Step = "Second layer?", Seed = string.Join(" + ", signs),
            Fitted = stack == null ? "no two-layer stack" : $"{ClassName(stack.Class)} {ThicknessText(best.Model)} (under-layer optics free)",
            MseBefore = pick.MseFinal, MseAfter = stack == null ? pick.MseFinal : best.Mse,
            Decision = replace ? $"replaced by the two-layer stack ({gate:0%} gate)"
                : stack == null ? "rejected: no eligible two-layer stack" : $"rejected: the stack is not {gate:0%} better",
        };
        pick.Ladder.Add(step);
        string line = $"Second layer? The {ClassName(pick.Class)} needs {string.Join(" and ", signs)}: a sign of a second " +
                      $"layer. Best stack: {step.Fitted}, RMSE {step.MseAfter:0.00} vs {pick.MseFinal:0.00} -- " + step.Decision + ".";
        pick.Trail.Add(line);
        if (!replace) return pick;
        // the stack goes on from the detection fit: its thicknesses, and the under-layer's optics as refined
        // there -- FIXED from here (only its thickness fits; the prompt lets the user define them instead)
        bool refined = !ReferenceEquals(best.Model, stack.Final);
        // a fresh candidate won: none of the complexities the stack's ladder kept are in it
        var lost = best.Fresh ? KeptSteps(stack.Ladder) : new List<string>();
        foreach (var s in lost)
            stack.Ladder.Add(new Fs8V2LadderStep { Step = s, MseBefore = stack.MseFinal, MseAfter = best.Mse, Decision = "REMOVED (the second-layer fit started without it)" });
        var under = StackLayers(best.Model).Bottom;
        LayerFactory.DisableFits(under.Material);
        under.Thickness.Fit = true;
        (stack.Final, stack.MseFinal) = PinSubSpectrumEg(data, best.Model, NcsMse(data, best.Model),
            lmIterations, stack.Trail, stack.Ladder, ct);
        (stack.Final, stack.MseFinal) = PruneUnphysicalOscillators(data, stack.Final, stack.MseFinal,
            lmIterations, stack.Trail, stack.Ladder, ct);
        (stack.Final, stack.MseFinal) = PruneInsensitiveOscillators(data, stack.Final, stack.MseFinal,
            lmIterations, stack.Trail, stack.Ladder, ct);
        (stack.Final, stack.MseFinal) = PinSubSpectrumEg(data, stack.Final, stack.MseFinal,
            lmIterations, stack.Trail, stack.Ladder, ct);
        rescore(stack);
        stack.Trail.Add(line);
        if (lost.Count > 0) stack.Trail.Add($"That fit started from a fresh candidate, without {string.Join(", ", lost)} (the ladder's above).");
        stack.Trail.Add(refined ? "The under-layer's optical constants: the AI's estimate refined in that detection fit, now fixed."
            : "The under-layer's optical constants: the AI's estimate (the detection fit did not improve on it), fixed.");
        return stack;
    }

    /// <summary>The stack class with the same two films in the other order ("cauchyOnTL" -> "tlOnCauchy"; on a given
    /// substrate "cauchyOnTLOnMetal" -> "tlOnCauchyOnMetal"), or null (one film on a substrate, "cauchyOnMetal", has none;
    /// nor has a metal film or the library SiO2: "metalOnCauchy" would read as the film-on-bulk-metal class).</summary>
    public static string OrderMirror(string cls)
    {
        const string OnSub = "OnMetal";
        if (cls != null && cls.EndsWith(OnSub, StringComparison.Ordinal))
            return OrderMirror(cls[..^OnSub.Length]) is { } films ? films + OnSub : null;
        var m = System.Text.RegularExpressions.Regex.Match(cls ?? "", "^([a-z]+)On([A-Z][A-Za-z0-9]*)$");
        if (!m.Success) return null;
        string top = m.Groups[1].Value, bot = m.Groups[2].Value;
        if (top == "metal" || bot is "Metal" or "SiO2") return null;
        string Lower(string x) => x.Equals("TL", StringComparison.Ordinal) ? "tl" : char.ToLowerInvariant(x[0]) + x[1..];
        string Upper(string x) => x == "tl" ? "TL" : char.ToUpperInvariant(x[0]) + x[1..];
        return $"{Lower(bot)}On{Upper(top)}";
    }

    /// <summary>A stack refitted to steady state with its under-layer's optical parameters free too (Cauchy A/B/C,
    /// oscillator Einf/Amp/En/Br/Eg) -- for comparing the two stack orders on equal terms: its RMSE and the best refit
    /// (null when none ran).</summary>
    private static (double Mse, ModelObject Model) FreeUnderlayerFit(EllipsometryData data, ModelObject final, int lmIterations, CancellationToken ct)
    {
        // multi-start (each thickness ×0.97 / 1 / 1.03): with the under-layer's optics free a single refit can stall in a
        // local minimum (Cauchy on Tauc-Lorentz at 4.7-10 where a nudged start reaches ~1)
        double best = double.PositiveInfinity;
        ModelObject bestModel = null;
        var starts = new[] { 0.97, 1.0, 1.03 }.SelectMany(a => new[] { 0.97, 1.0, 1.03 }.Select(b => (a, b))).ToList();
        System.Threading.Tasks.Parallel.ForEach(starts, new ParallelOptions { CancellationToken = ct }, st =>
        {
            var m = final.DeepClone<ModelObject>();
            var (top, bot) = StackLayers(m);
            if (top == null || bot == null) return;
            int bi = m.Layers.IndexOf(bot);
            foreach (var kv in Optimize.CollectAllParamsForModel(m))
                if (kv.Value.LayerIndex == bi && kv.Key.Split('.')[0] is "A" or "B" or "C" or "Einf" or "Amp" or "En" or "Br" or "Eg")
                    kv.Value.Ref.Fit = true;
            top.Thickness.SetValueSilently(top.Thickness.Value * st.a);
            bot.Thickness.SetValueSilently(bot.Thickness.Value * st.b);
            FitSteady(data, m, lmIterations, ct);
            FitSteady(data, m, lmIterations, ct);
            double mse = NcsMse(data, m);
            lock (starts) if (mse < best) (best, bestModel) = (mse, m);
        });
        return (best, bestModel);
    }

    /// <summary>The stack-order check took <paramref name="mirror"/>: its own final holds the under-layer at the network's
    /// estimate, which is what made it lose, so it goes on from its freed refit <paramref name="freed"/> -- the under-layer's
    /// optics as refined there, FIXED from here (only its thickness fits), and the ladder's end checks again (the refit moved
    /// the top's oscillators too), as the second-layer step's stack does.</summary>
    private static void TakeFreedOrder(EllipsometryData data, Fs8V2Path mirror, ModelObject freed, double mse, int lmIterations,
        CancellationToken ct)
    {
        var under = StackLayers(freed).Bottom;
        LayerFactory.DisableFits(under.Material);
        under.Thickness.Fit = true;
        (mirror.Final, mirror.MseFinal) = PinSubSpectrumEg(data, freed, mse, lmIterations, mirror.Trail, mirror.Ladder, ct);
        (mirror.Final, mirror.MseFinal) = PruneUnphysicalOscillators(data, mirror.Final, mirror.MseFinal, lmIterations, mirror.Trail, mirror.Ladder, ct);
        (mirror.Final, mirror.MseFinal) = PruneInsensitiveOscillators(data, mirror.Final, mirror.MseFinal, lmIterations, mirror.Trail, mirror.Ladder, ct);
        (mirror.Final, mirror.MseFinal) = PinSubSpectrumEg(data, mirror.Final, mirror.MseFinal, lmIterations, mirror.Trail, mirror.Ladder, ct);
        mirror.Trail.Add("The under-layer's optical constants: the AI's estimate refined in the stack-order check, now fixed.");
    }

    /// <summary>
    /// A picked metal-on-dielectric stack (metal film on Cauchy / thermal SiO2) with the order flipped: the dielectric
    /// on top of the metal film, as an air-exposed metal carries its oxide. No class is trained for it, so it is fitted
    /// from a thickness grid: the metal's optics (with its fitted second Lorentz) and both thicknesses free, the
    /// dielectric as in the stack (Cauchy A, B free; the SiO2 file fixed), no roughness. Null when the pick is not a
    /// metal-on-dielectric stack. The path is not a stack for the app (its metal is fitted, not the network's guess:
    /// no under-layer prompt).
    /// </summary>
    private static Fs8V2Path TryOxideOnMetal(EllipsometryData data, Fs8V2Path pick, TrainingRecipe recipe, int lmIterations,
        CancellationToken ct)
    {
        if (!recipe.Stacks.TryGetValue(pick.Class, out var rs) || rs.Top?.Class != "metal" || rs.Bottom == null || rs.Bottom.AsSubstrate)
            return null;
        var grid = from dm in new[] { 5.0, 10, 15, 20, 25, 30, 40 } from dd in new[] { 2.0, 5, 10, 20 } select (Metal: dm, Diel: dd);
        var best = grid.AsParallel().WithCancellation(ct).Select(g =>
        {
            var m = pick.Final.DeepClone<ModelObject>();
            foreach (var r in m.Layers.Where(l => l.Material is EMAModel { IsRoughness: true }).ToList()) m.Layers.Remove(r);
            var (metal, diel) = StackLayers(m);
            int im = m.Layers.IndexOf(metal), id = m.Layers.IndexOf(diel);
            (m.Layers[im], m.Layers[id]) = (diel, metal);
            LayerFactory.RecalculateLayerIndices(m);
            FitClassParams(metal, "metal");
            if (diel.Material is CauchyModel or GradedModel { Inner: CauchyModel }) FitClassParams(diel, "cauchy");
            metal.Thickness.Value = g.Metal; metal.Thickness.Fit = true;
            diel.Thickness.Value = g.Diel; diel.Thickness.Fit = true;
            FitSteady(data, m, 4 * lmIterations, ct);
            return (Model: m, Mse: NcsMse(data, m));
        }).ToList()
            // a real flipped stack: the metal still a metal film, the oxide still there
            .Where(x => StackLayers(x.Model) is var (top, bot) && top.Thickness.Value >= 1.0 && bot.Thickness.Value >= 1.0
                        && LayerIdentity("metal", bot, TopDMax(rs, recipe), recipe) == null)
            .OrderBy(x => x.Mse).FirstOrDefault();
        if (best.Model == null) return null;
        var (t, b) = StackLayers(best.Model);
        // named from the material it holds: a Cauchy under-layer may have been replaced by the library thermal SiO2
        string topName = t.Material is CauchyModel or GradedModel { Inner: CauchyModel } ? "Cauchy"
            : rs.Bottom.Class == null ? rs.Bottom.Label ?? "Oxide" : "Thermal SiO2";
        t.Name = $"{topName} (top, flipped)";
        b.Name = "Metal (under the oxide, flipped)";
        return new Fs8V2Path
        {
            Class = "oxideOnMetal",
            Base = new Fs8V2Candidate { Class = "oxideOnMetal", Model = best.Model, ThicknessAi = t.Thickness.Value,
                                        ThicknessScan = t.Thickness.Value, MseScan = best.Mse, MseFit = best.Mse },
            Final = best.Model, MseBase = best.Mse, MseFinal = best.Mse,
        };
    }

    /// <summary>A picked single film's signs of a second layer: a large index gradient or a thick roughness layer.
    /// Not on a high-index film (n(633) > <see cref="HighIndexN633"/>): those are often strongly graded and rough
    /// (user rule; 1L-33 nitride 44.4 nm: 41 % grading + 10.9 nm roughness, RMSE 0.96, went to a Cauchy-on-TL).</summary>
    private static List<string> SecondLayerSigns(Fs8V2Path p)
    {
        var signs = new List<string>();
        if (p.Base.IsStack || IsHighIndex(p.Final)) return signs;
        if (Film(p.Final).Material is GradedModel gm && Math.Abs(gm.Inhomogeneity.Value) >= LargeGradientPct)
            signs.Add($"{gm.Inhomogeneity.Value:0.0} % index grading (|grading| >= {LargeGradientPct:0} %)");
        if (p.Final.Layers.FirstOrDefault(l => l.Material is EMAModel { IsRoughness: true }) is { } rough
            && rough.Thickness.Value > LargeRoughnessNm)
            signs.Add($"{rough.Thickness.Value:0.0} nm roughness (> {LargeRoughnessNm:0} nm)");
        return signs;
    }

    /// <summary>n(633) above which a single film's grading/roughness is no sign of a second layer.</summary>
    public static double HighIndexN633 = 1.75;

    /// <summary>The film's host index at 633 nm (a graded film: its ungraded optics) is above <see cref="HighIndexN633"/>.</summary>
    private static bool IsHighIndex(ModelObject m)
    {
        var mat = Film(m).Material is GradedModel g ? g.Inner : Film(m).Material;
        double n = mat.CalculateOpticalConstants(new[] { 633.0 }).n[0];
        return n > HighIndexN633;
    }

    private static double Fin(Fs8V2Candidate c) => double.IsNaN(c.MseFit) ? c.MseScan : Math.Min(c.MseScan, c.MseFit);

    /// <summary>A stack layer's trained thickness limit (nm).</summary>
    private static double TopDMax(RecipeStack rs, TrainingRecipe recipe) =>
        rs.Top.Thickness != null ? Math.Max(rs.Top.Thickness.UniHi, rs.Top.Thickness.LogHi)
        : rs.Top.DMax < double.MaxValue ? rs.Top.DMax : Math.Max(recipe.Thickness.UniHi, recipe.Thickness.LogHi);

    /// <summary>Fit flags for a film on a bulk substrate (cauchyOnMetal, tlOnMetal): the film's thickness and training
    /// parameters, plus the substrate's metal parameters when <paramref name="substrateFree"/> (detection only).</summary>
    private static void PrepareFilmOnSubstrate(ModelObject m, RecipeStack rs, bool substrateFree)
    {
        m.LedCorrectionEnabled = true;
        m.IncludeDepolarization = false;
        foreach (var fp in Optimize.CollectAllParamsForModel(m).Values) fp.Ref.Fit = false;
        var film = Film(m);
        film.Name = $"{ClassName(rs.Top.Class)} film (AI v2)";
        film.Thickness.Fit = true;
        FitClassParams(film, rs.Top.Class);
        if (substrateFree)
        {
            var sub = m.Layers.First(l => l.IsSubstrate);
            sub.Name = "Metal substrate (AI estimate)";
            FitClassParams(sub, rs.Bottom.Class);
        }
        if (m.ThicknessNonUniformityEnabled) m.NonUniformityPercent.Fit = true;
    }

    /// <summary>Metal-substrate detection asks the user when the best film-on-metal fit (substrate optics free) has a
    /// RMSE + 1 at least this many times lower than the best pick on every trained substrate.</summary>
    public static double MetalSubstrateRatio = 3.0;   // 36-sample table: Cu 3.70, GaSb 3.20 vs the highest Si sample 2.60 (1L-16)

    /// <summary>A fitted Cauchy film with n(633) in this window looks like SiO2 (thermal 1.457, PECVD/doped up to ~1.50)
    /// and tries the Cauchy_X D term in the ladder.</summary>
    public static (double Lo, double Hi) SiO2LikeN633 = (1.42, 1.52);

    /// <summary>
    /// The result whose metal-substrate detection fit beats the best pick of <paramref name="results"/> (all
    /// substrates tried) by <see cref="MetalSubstrateRatio"/> on RMSE + 1 -- the sample looks like a film on a metal
    /// (or other absorbing) substrate, and the app asks for it. Null = no sign of one.
    /// </summary>
    public static Fs8V2Result MetalSubstrateSuspect(IReadOnlyList<Fs8V2Result> results)
    {
        var withMetal = results.Where(r => r.MetalSubstrate != null).OrderBy(r => Fin(r.MetalSubstrate)).FirstOrDefault();
        if (withMetal == null) return null;
        var best = results.OrderBy(r => r.Paths[0].MseFinal).First();
        // an opaque pick hides its substrate: always worth asking (the "substrate" it was fitted on means nothing)
        if (best.PickOpaque) return withMetal;
        double bestPick = best.Paths[0].MseFinal;
        return (Fin(withMetal.MetalSubstrate) + 1.0) * MetalSubstrateRatio <= bestPick + 1.0 ? withMetal : null;
    }

    /// <summary>The metal-substrate detection fit's substrate material (its optics as LM refined them).</summary>
    public static IMaterialModel EstimatedSubstrate(Fs8V2Result result) =>
        result.MetalSubstrate?.Model.Layers.First(l => l.IsSubstrate).Material;

    /// <summary>
    /// The AI fit on the USER's substrate (a metal, semiconductor... from the library or a saved layer), its optical
    /// constants FIXED. With the substrate-known experts (<see cref="KnownSubstrateAvailable"/>) the networks are given its
    /// n, k at the LEDs and propose one film (Cauchy, Tauc-Lorentz) and two films (Cauchy on Tauc-Lorentz, Tauc-Lorentz on
    /// Cauchy, Cauchy on Cauchy) on it: one film at its top-K thicknesses and the global thickness-scan minima with its
    /// optics, two films at their top-K x top-K thickness pairs (2-D scan, the under-layer's optics fixed at the AI's
    /// estimate as on Si); plus the detection fit's film. Without them: the film-on-metal experts' film optics of
    /// <paramref name="from"/>. Then the best few LM-fitted, each class's ladder, and the usual pick: the simplest stands
    /// unless a higher level cuts RMSE + 1 by 35 % per level (one film: its class's level; two films: their levels + 2);
    /// two films in either order are compared with the under-layer's optics free.
    /// </summary>
    public static Fs8V2Result RunOnSubstrate(EllipsometryData data, Fs8V2Result from, IMaterialModel substrate, string label,
        int lmIterations = 25, int lmCandidates = 6, Action<string> progress = null, CancellationToken ct = default)
    {
        bool known = KnownSubstrateAvailable;
        if (!known && from.MetalSubstrateCandidates.Count == 0) throw new InvalidOperationException("This AI model has no film-on-metal experts.");
        var meta = Experts(from.Substrate).Meta;
        var recipe = TrainingRecipe.Load();
        var floor = meta["complexity_floor"]?.ToObject<Dictionary<string, double>>() ?? new();
        double aoi = meta["aoi_deg"].Value<double>();
        int aIdx = 0;
        for (int i = 1; i < data.AnglesOfIncidence.Count && i < data.N.Count; i++)
            if (Math.Abs(data.AnglesOfIncidence[i] - aoi) < Math.Abs(data.AnglesOfIncidence[aIdx] - aoi)) aIdx = i;
        var depol = data.Depolarization != null && data.Depolarization.Count > aIdx
                    && data.Depolarization[aIdx]?.Length == data.Wavelengths.Length ? data.Depolarization[aIdx] : null;

        var subMat = substrate.DeepClone<IMaterialModel>();
        LayerFactory.DisableFits(subMat);
        // a model on the user's substrate: its layer replaces the template's substrate (optics fixed)
        ModelObject OnSubstrate(ModelObject template)
        {
            var m = template.DeepClone<ModelObject>();
            m.MuellerModeling = false;   // the AI fits N, C, S (a result the app applied may carry the data's modeling)
            int si = m.Layers.FindIndex(l => l.IsSubstrate);
            m.Layers[si] = LayerFactory.CreateSubstrate(subMat.DeepClone<IMaterialModel>(), label);
            LayerFactory.RecalculateLayerIndices(m);
            return m;
        }
        // one film on it at thickness d: the film's thickness and training parameters fit
        ModelObject FilmAt(ModelObject template, RecipeStack rs, double d)
        {
            var m = OnSubstrate(template);
            PrepareFilmOnSubstrate(m, rs, substrateFree: false);
            Film(m).Thickness.Value = d;
            return m;
        }

        progress?.Invoke($"Fitting the films on {label}...");
        var predicted = new Dictionary<string, Dictionary<string, double>>(from.Predicted);
        var levels = new Dictionary<string, int>();
        var notes = new List<string>();
        var cands = new List<Fs8V2Candidate>();
        if (known)
        {
            var km = KnownSub().Meta;
            var wl = km["wavelengths_nm"].ToObject<double[]>();
            var (nS, kS, _) = subMat.CalculateOpticalConstants(wl);
            var nk = new DenseTensor<float>(new[] { 1, wl.Length, 2 });
            for (int w = 0; w < wl.Length; w++) { nk[0, w, 0] = (float)nS[w]; nk[0, w, 1] = (float)kS[w]; }
            if (km["sub_nk_range"] is JObject rg)
            {
                double nLo = rg["n"][0].Value<double>(), nHi = rg["n"][1].Value<double>();
                double kLo = rg["k"][0].Value<double>(), kHi = rg["k"][1].Value<double>();
                if (nS.Any(v => v < nLo || v > nHi) || kS.Any(v => v < kLo || v > kHi))
                    notes.Add($"{label}: n {nS.Min():0.00}-{nS.Max():0.00}, k {kS.Min():0.00}-{kS.Max():0.00} at the LEDs, partly outside " +
                              $"the substrates the AI was trained on (n {nLo:0.00}-{nHi:0.0}, k {kLo:0.00}-{kHi:0.0}): its proposals are less reliable.");
            }
            var input = NetworkInput(data, km, null, out _, out _);
            Dictionary<string, float[]> so;
            using (var res = KnownSub().Session.Run(new[] { NamedOnnxValue.CreateFromTensor("ncsd01", input), NamedOnnxValue.CreateFromTensor("sub_nk", nk) }))
                so = res.ToDictionary(r => r.Name, r => r.AsEnumerable<float>().ToArray());
            string layersDir = Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, "layers");
            var (oxide, _) = TrainingRecipe.LoadLibraryFile(layersDir, NativeOxideMaterial);
            var subLayer = LayerFactory.CreateSubstrate(subMat.DeepClone<IMaterialModel>(), label);
            foreach (var st in km["stacks"].ToObject<string[]>())
            {
                ct.ThrowIfCancellationRequested();
                if (!recipe.Stacks.TryGetValue(st, out var rs)) continue;
                levels[st] = km["class_levels"]?[st]?.Value<int>() ?? 0;
                var sampler = new TrainingStackSampler(recipe, st, "si", data.Wavelengths, subLayer, oxide, layersDir);
                var phys = Decode((JArray)km["targets"][st], so[$"params_{st}"]);
                predicted[st] = phys;
                var labels = km["labels"][st].ToObject<string[]>().ToDictionary(n => n, n => phys[n]);
                // the network has no substrate labels (the substrate is given): placeholders for the training's builder,
                // whose substrate layer the user's then replaces
                var bounds = sampler.LabelBounds;
                foreach (var n in sampler.LabelNames.Where(n => !n.StartsWith("Thickness", StringComparison.Ordinal) && !labels.ContainsKey(n)))
                    labels[n] = bounds.TryGetValue(n, out var r) ? 0.5 * (r.Lo + r.Hi) : 0;
                var cx = km["complexities"][st].ToObject<string[]>().ToDictionary(n => n, n => 0.0);
                float[] dt = so[$"thick_topk_top_{st}"], pt = so[$"thick_topk_prob_top_{st}"];
                if (rs.Bottom.AsSubstrate)
                {
                    // one film: its top-K thicknesses, then the global thickness-scan minima with its optics
                    labels["Thickness_top"] = dt[0];
                    labels["Thickness_bot"] = 0;
                    var template = sampler.BuildModel(labels, cx);
                    for (int a = 0; a < dt.Length; a++)
                    {
                        var m = FilmAt(template, rs, dt[a]);
                        cands.Add(new Fs8V2Candidate { Class = st, Rank = a + 1, Probability = pt[a], ThicknessAi = dt[a], Model = m, MseAi = NcsMse(data, m) });
                    }
                    foreach (var d in GlobalMinima(data, FilmAt(template, rs, dt[0]), 1.0, TopDMax(rs, recipe), 4))
                    {
                        if (dt.Any(x => Math.Abs(x - d) <= 0.10 * Math.Max(x, d))) continue;
                        var m = FilmAt(template, rs, d);
                        cands.Add(new Fs8V2Candidate { Class = st, ThicknessAi = d, Model = m, MseAi = NcsMse(data, m) });
                    }
                    continue;
                }
                // two films: every top-K x top-K thickness pair
                float[] db = so[$"thick_topk_bot_{st}"], pb = so[$"thick_topk_prob_bot_{st}"];
                for (int a = 0; a < dt.Length; a++)
                    for (int b = 0; b < db.Length; b++)
                    {
                        labels["Thickness_top"] = dt[a];
                        labels["Thickness_bot"] = db[b];
                        var m = OnSubstrate(sampler.BuildModel(labels, cx));
                        PrepareStackForApp(m, rs);
                        cands.Add(new Fs8V2Candidate
                        {
                            Class = st, Rank = a + 1, RankBot = b + 1, Probability = pt[a] * pb[b],
                            ThicknessAi = dt[a], ThicknessAiBot = db[b], Model = m, MseAi = NcsMse(data, m),
                        });
                    }
            }
        }
        foreach (var g in from.MetalSubstrateCandidates.GroupBy(c => c.Class))
        {
            var rs = recipe.Stacks[g.Key];
            if (!known)
            {
                // the network's film optics (rank 1's model before the detection fit changed it is rebuilt by the
                // thickness reset) at each top-K thickness and the global thickness-scan minima
                var net = g.Where(c => double.IsNaN(c.MseFit) || c.MseFit >= c.MseScan).Select(c => c.Model).FirstOrDefault() ?? g.First().Model;
                var starts = g.Select(c => c.ThicknessAi).ToList();
                foreach (var d in GlobalMinima(data, FilmAt(net, rs, g.First().ThicknessAi), 1.0, TopDMax(rs, recipe), 4))
                    if (!starts.Any(s => Math.Abs(s - d) <= 0.10 * Math.Max(s, d))) starts.Add(d);
                foreach (var d in starts)
                {
                    var m = FilmAt(net, rs, d);
                    cands.Add(new Fs8V2Candidate { Class = g.Key, ThicknessAi = d, Model = m, MseAi = NcsMse(data, m) });
                }
            }
            // the detection fit's film (substrate optics free there) is one more start
            var fitted = g.OrderBy(Fin).First().Model;
            var mf = FilmAt(fitted, rs, Film(fitted).Thickness.Value);
            cands.Add(new Fs8V2Candidate { Class = g.Key, ThicknessAi = Film(fitted).Thickness.Value, Model = mf, MseAi = NcsMse(data, mf) });
        }
        var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };
        Parallel.ForEach(cands, po, c =>
        {
            if (c.IsStack) ScanStack(data, c);
            else ScanThickness(data, c);
        });
        Parallel.ForEach(cands.OrderBy(c => c.MseScan).Take(lmCandidates)
            .Concat(cands.GroupBy(c => c.Class).Select(g => g.OrderBy(c => c.MseScan).First())).Distinct(), po, c =>
        {
            var fitted = c.Model.DeepClone<ModelObject>();
            FitSteady(data, fitted, lmIterations, ct);
            c.MseFit = NcsMse(data, fitted);
            if (c.MseFit < c.MseScan) c.Model = fitted;
        });

        progress?.Invoke($"Checking complexities on {label}...");
        // one film: its class's level (the experts'); two films: the export's (their levels + 2)
        int Level(string st) => levels.TryGetValue(st, out var l) ? l : meta["class_levels"]?[recipe.Stacks[st].Top.Class]?.Value<int>() ?? 0;
        var paths = cands.GroupBy(c => c.Class).Select(g => new Fs8V2Path { Class = g.Key, Base = g.OrderBy(Fin).First() }).ToList();
        Parallel.ForEach(paths, po, p =>
        {
            p.Trail.Add($"Substrate: {label}, defined by you (optical constants fixed).");
            p.Trail.AddRange(notes);
            // grading on the film or a stack's top (the under-layer's optics stay fixed: user rule)
            string grade = recipe.Stacks[p.Class].GradeLayer == "top" ? "top" : null;
            (p.Final, p.MseBase, p.MseFinal) = DecideComplexities(data, p.Base.Model,
                predicted.TryGetValue(p.Class, out var pr) ? pr : new(), floor, "metal", depol, lmIterations, p.Trail, p.Ladder, ct, grade);
            p.Level = Level(p.Class);
            p.Score = p.MseFinal;
            if (p.Base.IsStack && StackViolation(p.Class, p.Final, recipe) is { } why)
            {
                p.NotClass = why;
                p.Trail.Add($"Not a {ClassName(p.Class)} after the fit: {why} -- not eligible for the pick.");
            }
        });
        var eligible = paths.Where(p => p.NotClass == null).ToList();
        if (eligible.Count == 0) eligible = paths;
        var byLevel = eligible.OrderBy(p => p.Level).ThenBy(p => p.MseFinal).ToList();
        var pick = byLevel[0];
        foreach (var p in byLevel.Skip(1))
        {
            int climb = p.Level - pick.Level;
            if (climb > 0 && p.MseFinal + 1.0 <= Math.Pow(1 - 0.35, climb) * (pick.MseFinal + 1.0)) pick = p;
        }
        // a single film with signs of a second layer (large grading, thick roughness, or a poor fit: the user's substrate is
        // opaque, as Si): the two-film paths, refitted with their under-layer's optics free, only have to clear one gate
        pick = SecondLayerStep(data, pick, eligible, cands, recipe, poorFitSign: true, Level, p => p.Score = p.MseFinal, lmIterations, ct);
        // two films in the other order (Cauchy on Tauc-Lorentz vs Tauc-Lorentz on Cauchy): each holds its under-layer's
        // optics at the network's estimate, so both are compared with them freed, as on Si
        if (pick.Base.IsStack && OrderMirror(pick.Class) is { } mirrorCls
            && eligible.FirstOrDefault(p => p.Class == mirrorCls && p != pick) is { } mirror && !ct.IsCancellationRequested)
        {
            progress?.Invoke("Checking the stack order...");
            var (fp, _) = FreeUnderlayerFit(data, pick.Final, lmIterations, ct);
            var (fm, freed) = FreeUnderlayerFit(data, mirror.Final, lmIterations, ct);
            string broken = fm < fp ? StackViolation(mirror.Class, freed, recipe) : null;
            bool swap = fm < fp && broken == null;
            string line = $"Stack order (under-layer optics freed for the comparison): {ClassName(pick.Class)} RMSE {fp:0.00}, " +
                          $"{ClassName(mirror.Class)} {fm:0.00} -- " + (swap ? $"{ClassName(mirror.Class)} taken"
                              : broken != null ? $"kept (that refit is no longer a two-layer stack: {broken})" : "kept") + ".";
            pick.Trail.Add(line);
            if (swap)
            {
                mirror.Trail.Add(line);
                TakeFreedOrder(data, mirror, freed, fm, lmIterations, ct);
                mirror.Score = mirror.MseFinal;
                pick = mirror;
            }
        }
        pick.Trail.Insert(1, $"Chosen on {label}: " + string.Join(", ", paths.OrderBy(p => p.Level).Select(p =>
            $"{ClassName(p.Class)} {ThicknessText(p.Final)} RMSE {p.MseFinal:0.00}" + (p.NotClass != null ? " (not eligible)" : ""))) + ".");
        var result = new Fs8V2Result
        {
            Substrate = from.Substrate, SubstrateNote = $"Substrate: {label}, defined by you (optical constants fixed).",
            Predicted = predicted, RouterProb = from.RouterProb, Candidates = cands.OrderBy(Fin).ToList(),
            Paths = new[] { pick }.Concat(paths.Where(p => p != pick).OrderBy(p => p.Score)).ToList(), Best = pick.Base,
            FitSubstrateKey = "metal", Levels = paths.ToDictionary(p => p.Class, p => p.Level),
        };
        (result.Final, result.MseBase, result.MseFinal, result.Trail, result.Ladder) = (pick.Final, pick.MseBase, pick.MseFinal, pick.Trail, pick.Ladder);
        return result;
    }

    // ---------------- complexities: the decision tree ----------------

    /// <summary>The ladder, in physics order. The Cauchy Urbach tail comes first: kAmp alone (Exp and Eg held), then Exp
    /// only once kAmp is accepted (non-zero); Eg is never fitted or varied.</summary>
    private static readonly string[] PhysicsOrder = { "urbachTail", "urbachExp", "nonUniformityPct", "roughnessNm", "gradingPct", "backsidePct" };

    private static CauchyModel FilmCauchy(ModelObject m) =>
        (Film(m).Material is GradedModel g ? g.Inner : Film(m).Material) as CauchyModel;

    /// <summary>
    /// Which complexities the model gets. Each ELIGIBLE one (physics gates: non-uniformity needs a film over ~100 nm or
    /// measured depolarization; grading a film of 20 nm or more; backside a transparent substrate; roughness always) is
    /// added -- seeded by the network's prediction when it is above the detection floor, else a default -- and
    /// LM-fitted. Roughness, grading and roughness + grading are first each fitted from the standard model and judged
    /// against it (RMSE -25 % / -25 % / -50 %; near-ties go to roughness, then grading). Then the others: the best
    /// single step that cuts the RMSE by 25 % (fitted value above the floor, not at a bound) is kept, and the rest
    /// are tried again on top of it. Then each kept one is removed again: if the fit is less
    /// than 5 % worse without it, it goes (Occam). Every decision is written to the trail. Backside reflection is tried
    /// the same way but only on (at <see cref="BacksideOnPct"/>) or off: its % is never fitted. <paramref name="inherited"/>:
    /// complexity keys <paramref name="baseModel"/> already holds (a single film refitted on an under-layer): not tried
    /// again, only Occam's removal test.
    /// </summary>
    private static (ModelObject Model, double MseBase, double MseFinal) DecideComplexities(EllipsometryData data,
        ModelObject baseModel, Dictionary<string, double> predicted, Dictionary<string, double> floor, string substrate,
        double[] depol, int lmIterations, List<string> trail, List<Fs8V2LadderStep> ladder, CancellationToken ct,
        string grade = "top", IReadOnlyCollection<string> inherited = null)
    {
        const double AddGate = 0.25, PairGate = 0.50, RemoveGate = 0.05;   // RMSE reductions
        // the standard model, fitted to steady state: every step is judged against a converged baseline
        var cur = baseModel.DeepClone<ModelObject>();
        FitSteady(data, cur, lmIterations, ct);
        double curMse = NcsMse(data, cur);
        // a converged oscillator film can still sit in a local minimum of its optics next to the right one (1L-32 ZnO
        // TL: LM stops at 3.74 in 2 iterations; from the thickness 3 % off it runs on to 0.99 at the right 35.1 nm,
        // where at 3.74 roughness then soaked up the misfit): two nudged, longer restarts, kept only if better
        if (Film(cur).Material is OscillatorModel or GradedModel { Inner: OscillatorModel } && !ct.IsCancellationRequested)
        {
            var nudged = new[] { 0.97, 1.03 }.AsParallel().Select(f =>
            {
                var m = cur.DeepClone<ModelObject>();
                Film(m).Thickness.Value *= f;
                FitSteady(data, m, 4 * lmIterations, ct);
                return (Model: m, Mse: NcsMse(data, m));
            }).OrderBy(x => x.Mse).First();
            if (nudged.Mse < curMse * 0.95) (cur, curMse) = nudged;
        }
        double baseMse = curMse;
        // the Urbach slope before the ladder (Occam's "without it"); an inherited fitted slope: the default one
        double exp0 = inherited?.Contains("urbachExp") == true ? new CauchyParameters().Exp.Value : FilmCauchy(cur)?.Params.Exp.Value ?? 0;
        // FIRST the dispersion: a fitted Drude + one-Lorentz metal (the network's L2_on said off) tries a second Lorentz
        // before any complexity is judged -- the right optical model before roughness/grading soak up its misfit
        (cur, curMse) = TrySecondLorentz(data, cur, curMse, lmIterations, trail, ladder, ct);
        // roughness thicker than the film is turned off (user rule, in the tries below) -- but when it fits that thick,
        // the film itself is too thin: off, the film gets its thickness (half: a 50 % EMA) and is refitted; kept as the
        // new standard model when that cuts the RMSE by 25 % (native oxide 1.5 nm: the Cauchy base fitted 0.0 nm at
        // 6.09 with a 0.62 nm "roughness" doing the work; as a 0.8 nm film it is 0.25)
        if (!ct.IsCancellationRequested)
        {
            var probe = cur.DeepClone<ModelObject>();
            Add(probe, "roughnessNm", Seeds("roughnessNm", Pred("roughnessNm"), Floor("roughnessNm"), cur)[0], grade);
            FitSteady(data, probe, lmIterations, ct);
            if (RoughThickerThanFilm(probe))
            {
                double rough = probe.Layers.First(l => l.Material is EMAModel { IsRoughness: true }).Thickness.Value;
                double dStart = Film(probe).Thickness.Value + rough / 2;
                var m = cur.DeepClone<ModelObject>();
                Film(m).Thickness.Value = dStart;
                FitSteady(data, m, lmIterations, ct);
                double mse = NcsMse(data, m);
                string what = $"the film refitted from {dStart:0.00} nm: {Film(m).Thickness.Value:0.00} nm";
                // a film that collapses (under 1 nm) on the fixed native oxide IS the native oxide, at another thickness
                // (1.5 nm native oxide vs the model's fixed 2 nm: the Cauchy went to 0.8 nm with n 0.88): the film takes
                // the oxide's optics (fixed) and the oxide's thickness plus its own, and only that thickness fits
                var fm = Film(cur);
                int fi = cur.Layers.IndexOf(fm);
                if (Film(m).Thickness.Value < 1.0 && fi > 0 && cur.Layers[fi - 1] is { IsSubstrate: false } ox && !ox.Thickness.Fit
                    && ox.Material is not EMAModel)
                {
                    var o = cur.DeepClone<ModelObject>();
                    var film = o.Layers[fi];
                    var under = o.Layers[fi - 1];
                    film.Material = under.Material.DeepClone<IMaterialModel>();
                    LayerFactory.DisableFits(film.Material);
                    film.Name = under.Name;
                    film.Thickness.Value = under.Thickness.Value + dStart;
                    film.Thickness.Fit = true;
                    o.Layers.RemoveAt(fi - 1);
                    LayerFactory.RecalculateLayerIndices(o);
                    FitSteady(data, o, lmIterations, ct);
                    double om = NcsMse(data, o);
                    if (om < mse) { m = o; mse = om; what = $"the film is the native oxide: {under.Name} {Film(o).Thickness.Value:0.00} nm (optics fixed)"; }
                }
                double cut = 1 - mse / Math.Max(1e-12, curMse);
                bool keep = cut >= AddGate;
                trail.Add($"Roughness fits thicker than the film ({rough:0.00} nm on {Film(probe).Thickness.Value:0.00} nm): off; {what}, " +
                          $"RMSE {curMse:0.00} -> {mse:0.00}" + (keep ? " -- the new standard model." : " -- no better, kept as it was."));
                if (keep) { cur = m; curMse = mse; }
            }
        }
        // the fitted films (a stack: both layers; not the fixed native oxide) -- non-uniformity spreads the whole stack
        double filmD = cur.Layers.Where(l => !l.IsSubstrate && l.Thickness.Fit && l.Material is not EMAModel { IsRoughness: true }).Sum(l => l.Thickness.Value);
        double gradeD = GradeFilm(cur, grade)?.Thickness.Value ?? 0;
        double maxD = depol?.Max() ?? 0;
        double Floor(string k) => k switch
        {
            "urbachTail" => 1e-5,    // kAmp: any real tail
            "urbachExp" => 0.01,
            _ => floor.TryGetValue(k, out var f) ? f : 0.5,
        };
        double Pred(string k) => predicted.TryGetValue(k, out var v) ? v : 0;
        // user rule: a complexity stays when the data sees it (value >= DeterminedRatio x its error bar) OR removing it
        // and refitting costs at least the add gate -- on a poor fit the error bars are inflated by the misfit (1L-16
        // Si3N4: grading -1.75 % at 1.3x its error bar, yet without it 12.78 -> 19.43, and a two-layer stack won). A
        // pair member that is not needed leaves its refit WITHOUT it (Reduced, on the other member's keys): that refit
        // starts from the pair's solution and can land lower than the member's own try (1L-16 TL: roughness alone 19.43
        // from the standard model, 13.86 from the pair's)
        (bool Undetermined, string Text, ModelObject Reduced, double ReducedMse, string[] ReducedKeys) Undetermined(
            ModelObject m, double mse, string[] keys)
        {
            var ratios = ErrorRatios(data, m);
            string text = RatioText(ratios, m, keys, grade);
            foreach (var k in keys)
            {
                if (Determined(ratios, m, k, grade)) continue;
                double without = curMse;
                ModelObject r = null;
                if (keys.Length > 1)
                {
                    r = m.DeepClone<ModelObject>();
                    Remove(r, k, grade);
                    FitSteady(data, r, lmIterations, ct);
                    without = NcsMse(data, r);
                }
                bool needed = 1 - mse / Math.Max(1e-12, without) >= AddGate;
                text = text.TrimEnd(']') + $"; without {Label(k)} RMSE {without:0.00}" + (needed ? ": still needed]" : "]");
                if (!needed) return (true, text, r, without, keys.Where(x => x != k).ToArray());
            }
            return (false, text, null, double.NaN, null);
        }

        var eligible = new List<string>();
        foreach (var k in PhysicsOrder)
        {
            string why = k switch
            {
                "nonUniformityPct" => filmD >= 100 || maxD > 0.01 ? null : $"film {filmD:0} nm and depolarization {maxD:0.000}: no signature",
                "gradingPct" => grade == null ? "the stack's top layer is not graded; the under-layer's optics stay fixed" : gradeD >= 20 ? null : $"film {gradeD:0.0} nm: too thin to show a depth profile",
                "backsidePct" => substrate is "glass" or "sio2" ? null : "opaque substrate",
                "urbachTail" or "urbachExp" => FilmCauchy(cur) != null ? null : "not a Cauchy film",
                _ => null,
            };
            if (why != null)
            {
                trail.Add($"{Label(k)}: not eligible ({why}).");
                ladder.Add(new Fs8V2LadderStep { Step = Label(k), Decision = "not eligible: " + why });
            }
            else eligible.Add(k);
        }
        // guidance: the network's predictions above their floor go first (strongest evidence first), then physics order
        eligible = eligible.OrderByDescending(k => Math.Abs(Pred(k)) >= Floor(k) ? Math.Abs(Pred(k)) / Floor(k) : 0)
            .ThenBy(k => Array.IndexOf(PhysicsOrder, k)).ToList();
        foreach (var k in eligible.Where(k => inherited?.Contains(k) != true))   // an inherited one is not tried: its line below
            trail.Add(k == "backsidePct" ? $"{Label(k)}: AI predicted {Fmt(k, Pred(k))}; tried on, at {Fmt(k, BacksideOnPct)} (the % is not fitted)."
                : !predicted.ContainsKey(k) ? $"{Label(k)}: not predicted by the AI (default seed)."
                : $"{Label(k)}: AI predicted {Fmt(k, Pred(k))}" +
                  (Math.Abs(Pred(k)) >= Floor(k) ? " (above its floor: seeds the try)." : " (below its floor: default seed)."));

        var accepted = new List<string>();
        if (cur.IncludeBacksideReflection && eligible.Remove("backsidePct"))
        {
            // in the base model (predicted at or above the recipe's off threshold): kept unless Occam removes it
            accepted.Add("backsidePct");
            trail.Add($"{Label("backsidePct")}: in the base model (AI {Fmt("backsidePct", Pred("backsidePct"))}), on at {Fmt("backsidePct", Value(cur, "backsidePct"))}.");
            ladder.Add(new Fs8V2LadderStep
            {
                Step = Label("backsidePct"), Seed = Fmt("backsidePct", Pred("backsidePct")) + " (AI)",
                Fitted = Fmt("backsidePct", Value(cur, "backsidePct")), MseBefore = curMse, MseAfter = curMse,
                Decision = "in the base model (AI predicted it)",
            });
        }
        // complexities the base model already holds (a single film refitted on an under-layer): not tried again, kept
        // unless Occam removes them
        foreach (var k in inherited ?? Array.Empty<string>())
        {
            eligible.Remove(k);
            accepted.Add(k);
            string value = Fmt(k, Value(cur, k, grade));
            trail.Add($"{Label(k)}: kept from the single film ({value}) unless Occam removes it.");
            ladder.Add(new Fs8V2LadderStep
            {
                Step = Label(k), Seed = "from the single film", Fitted = value, MseBefore = curMse, MseAfter = curMse,
                Decision = "ADDED (from the single film; Occam tests it)",
            });
        }

        // roughness / grading: roughness, grading and roughness + grading are EACH fitted from the standard model (no
        // complexities) and judged against it -- 25 %, 25 % and 50 % RMSE cuts. The best that passes sets the bar;
        // any option within 10 % of its RMSE qualifies too, and the order roughness > grading > both picks among
        // them (a TL that can't quite reproduce the dispersion lets a small grading soak up a little more misfit than
        // the true roughness: AlN 1.82 nm roughness -21 % vs grading -27 %)
        if (eligible.Contains("roughnessNm") || eligible.Contains("gradingPct"))
        {
            const double TieBand = 0.10;
            var options = new[] { new[] { "roughnessNm" }, new[] { "gradingPct" }, new[] { "roughnessNm", "gradingPct" } }
                .Where(keys => keys.All(eligible.Contains)).ToList();
            var tries = new List<(int Order, string[] Keys, ModelObject Model, double Mse, bool Pass, bool Real, Fs8V2LadderStep Row)>();
            for (int o = 0; o < options.Count && !ct.IsCancellationRequested; o++)
            {
                var keys = options[o];
                IEnumerable<double[]> seedSets = new[] { Array.Empty<double>() };
                foreach (var k in keys)
                    seedSets = seedSets.SelectMany(s => Seeds(k, Pred(k), Floor(k), cur).Select(v => s.Append(v).ToArray())).ToList();
                foreach (var seeds in seedSets)
                {
                    var m = cur.DeepClone<ModelObject>();
                    for (int i = 0; i < keys.Length; i++) Add(m, keys[i], seeds[i], grade);
                    FitSteady(data, m, lmIterations, ct);
                    double mse = NcsMse(data, m);
                    double cut = 1 - mse / Math.Max(1e-12, curMse);
                    double gate = keys.Length > 1 ? PairGate : AddGate;
                    bool thick = keys.Contains("roughnessNm") && RoughThickerThanFilm(m);
                    bool real = !thick && keys.All(k => Math.Abs(Value(m, k, grade)) >= Floor(k) && !AtBound(m, k, grade));
                    // the data must see it: value at least DeterminedRatio x its error bar
                    bool undetermined = false;
                    string ratioText = "";
                    (bool, string, ModelObject Model, double Mse, string[] Keys) reduced = default;
                    if (real)
                    {
                        reduced = Undetermined(m, mse, keys);
                        (undetermined, ratioText) = (reduced.Item1, reduced.Item2);
                        real = !undetermined;
                    }
                    var row = new Fs8V2LadderStep
                    {
                        Step = string.Join(" + ", keys.Select(Label)),
                        Seed = string.Join(", ", keys.Select((k, i) => Fmt(k, seeds[i]))),
                        Fitted = string.Join(", ", keys.Select(k => Fmt(k, Value(m, k, grade)))),
                        MseBefore = curMse, MseAfter = mse,
                        Decision = thick ? "rejected: roughness thicker than the film"
                            : undetermined ? $"rejected: error bar over 1/{DeterminedRatio:0} of the value (not determined)"
                            : !real ? "rejected: value at its floor or a bound"
                            : cut < gate ? $"rejected: RMSE {Math.Round(-cut * 100):+0;-0;0} % (gate -{gate * 100:0} %)"
                            : $"passes (RMSE {Math.Round(-cut * 100):+0;-0;0} %)",
                    };
                    trail.Add($"  try {row.Step} from the standard model (seed {row.Seed}): fitted {row.Fitted}{ratioText}, " +
                              $"RMSE {curMse:0.00} -> {mse:0.00} ({Math.Round(-cut * 100):+0;-0;0} %)" + (undetermined ? " -- not determined" : ""));
                    ladder.Add(row);
                    tries.Add((o, keys, m, mse, cut >= gate && real, real, row));
                    // the pair's refit without its unneeded member: another try of the remaining member
                    if (undetermined && reduced.Model is { } rm && reduced.Keys is [var rk])
                    {
                        double rcut = 1 - reduced.Mse / Math.Max(1e-12, curMse);
                        bool rthick = rk == "roughnessNm" && RoughThickerThanFilm(rm);
                        bool rreal = !rthick && Math.Abs(Value(rm, rk, grade)) >= Floor(rk) && !AtBound(rm, rk, grade);
                        var rrow = new Fs8V2LadderStep
                        {
                            Step = Label(rk), Seed = $"from {row.Step}", Fitted = Fmt(rk, Value(rm, rk, grade)),
                            MseBefore = curMse, MseAfter = reduced.Mse,
                            Decision = rthick ? "rejected: roughness thicker than the film" : !rreal ? "rejected: value at its floor or a bound"
                                : rcut < AddGate ? $"rejected: RMSE {Math.Round(-rcut * 100):+0;-0;0} % (gate -{AddGate * 100:0} %)"
                                : $"passes (RMSE {Math.Round(-rcut * 100):+0;-0;0} %)",
                        };
                        trail.Add($"  try {rrow.Step} from that pair's fit: fitted {rrow.Fitted}, RMSE {curMse:0.00} -> {reduced.Mse:0.00} ({Math.Round(-rcut * 100):+0;-0;0} %)");
                        ladder.Add(rrow);
                        tries.Add((options.FindIndex(x => x.Length == 1 && x[0] == rk), new[] { rk }, rm, reduced.Mse, rcut >= AddGate && rreal, rreal, rrow));
                    }
                }
            }
            var passed = tries.Where(x => x.Pass).ToList();
            if (passed.Count > 0)
            {
                double bar = passed.Min(x => x.Mse);
                var win = tries.Where(x => x.Real && x.Mse <= bar * (1 + TieBand))
                    .OrderBy(x => x.Order).ThenBy(x => x.Mse).First();
                foreach (var x in tries.Where(x => x.Pass && x.Row != win.Row))
                    x.Row.Decision += $", but {win.Row.Step} is preferred";
                win.Row.Decision = $"ADDED (RMSE {Math.Round(-(1 - win.Mse / curMse) * 100):+0;-0;0} %" +
                                   (win.Pass ? ")" : $"; within {TieBand:0%} of the best and first in order)");
                trail.Add($"ADDED {win.Row.Step} {win.Row.Fitted}: RMSE {curMse:0.00} -> {win.Mse:0.00}.");
                accepted.AddRange(win.Keys);
                cur = win.Model;
                curMse = win.Mse;
            }
            eligible.RemoveAll(k => k is "roughnessNm" or "gradingPct");   // decided: not re-tried by the ladder below
        }

        // the other complexities (Urbach tail, non-uniformity, backside), one at a time on top
        while (accepted.Count < 5 && !ct.IsCancellationRequested)
        {
            var passing = new List<(string[] Keys, ModelObject Model, double Mse, string Seed)>();
            var roundSteps = new List<Fs8V2LadderStep>();
            // single steps (the Urbach slope only once the tail is in, kAmp non-zero); roughness and grading were decided above
            var steps = eligible.Where(k => !accepted.Contains(k) && (k != "urbachExp" || accepted.Contains("urbachTail")))
                .Select(k => new[] { k }).ToList();
            foreach (var keys in steps)
            {
                // every combination of the members' seeds (grading tries both signs)
                IEnumerable<double[]> seedSets = new[] { Array.Empty<double>() };
                foreach (var k in keys)
                    seedSets = seedSets.SelectMany(s => Seeds(k, Pred(k), Floor(k), cur).Select(v => s.Append(v).ToArray())).ToList();
                foreach (var seeds in seedSets)
                {
                    var m = cur.DeepClone<ModelObject>();
                    for (int i = 0; i < keys.Length; i++) Add(m, keys[i], seeds[i], grade);
                    FitSteady(data, m, lmIterations, ct);
                    double mse = NcsMse(data, m);
                    double cut = 1 - mse / Math.Max(1e-12, curMse);
                    double gate = keys.Length > 1 ? PairGate : AddGate;
                    bool thick = keys.Contains("roughnessNm") && RoughThickerThanFilm(m);
                    bool real = !thick && keys.All(k => Math.Abs(Value(m, k, grade)) >= Floor(k) && !AtBound(m, k, grade));
                    bool undetermined = false;
                    if (real && cut >= gate)
                    {
                        undetermined = Undetermined(m, mse, keys).Undetermined;
                        real = !undetermined;
                    }
                    string label = string.Join(" + ", keys.Select(Label));
                    string seedText = string.Join(", ", keys.Select((k, i) => Fmt(k, seeds[i]) +
                        (k != "backsidePct" && predicted.ContainsKey(k) && Math.Abs(Pred(k)) >= Floor(k) ? " (AI)" : "")));
                    string fitted = string.Join(", ", keys.Select(k => Fmt(k, Value(m, k, grade))));
                    string verdict = thick ? " -- roughness thicker than the film: off" : cut < gate ? $" -- under the {gate * 100:0} % gate"
                        : undetermined ? " -- error bar too large (not determined)" : !real ? " -- value at its floor or a bound" : "";
                    trail.Add($"  try {label} (seed {seedText}): {(keys.Contains("backsidePct") ? "on at" : "fitted")} {fitted}, RMSE {curMse:0.00} -> {mse:0.00} " +
                              $"({Math.Round(cut * 100):+0;-0;0} %){verdict}");
                    roundSteps.Add(new Fs8V2LadderStep
                    {
                        Step = label, Seed = seedText, Fitted = fitted, MseBefore = curMse, MseAfter = mse,
                        Decision = cut < gate ? $"rejected: RMSE {Math.Round(-cut * 100):+0;-0;0} % (gate -{gate * 100:0} %)"
                            : thick ? "rejected: roughness thicker than the film"
                            : undetermined ? $"rejected: error bar over 1/{DeterminedRatio:0} of the value (not determined)"
                            : !real ? "rejected: value at its floor or a bound" : $"passes (RMSE {Math.Round(-cut * 100):+0;-0;0} %)",
                    });
                    if (cut >= gate && real) passing.Add((keys, m, mse, seedText));
                }
            }
            // the step with the lowest RMSE
            var bestTry = passing.OrderBy(x => x.Mse).Cast<(string[] Keys, ModelObject Model, double Mse, string Seed)?>().FirstOrDefault();
            if (bestTry == null)
            {
                ladder.AddRange(roundSteps);
                break;
            }
            var b = bestTry.Value;
            string bLabel = string.Join(" + ", b.Keys.Select(Label));
            // this round: the winner is "added"; the others that passed are re-tried next round on top of it
            foreach (var s in roundSteps)
                if (s.Step == bLabel && s.Seed == b.Seed) s.Decision = $"ADDED (RMSE {Math.Round(-(1 - b.Mse / curMse) * 100):+0;-0;0} %)";
                else if (s.Decision.StartsWith("passes")) s.Decision += ", but another step was better: re-tried next";
            ladder.AddRange(roundSteps);
            trail.Add($"ADDED {bLabel} {string.Join(", ", b.Keys.Select(k => Fmt(k, Value(b.Model, k, grade))))}: MSE {curMse:0.0} -> {b.Mse:0.0}.");
            accepted.AddRange(b.Keys);
            cur = b.Model;
            curMse = b.Mse;
        }

        // Occam: each accepted complexity must still earn its place with the others present
        foreach (var k in accepted.ToList())
        {
            if (!accepted.Contains(k)) continue;   // the slope, gone with its tail
            var m = cur.DeepClone<ModelObject>();
            Remove(m, k, grade);
            // without the slope = at the slope it started from (Fit off alone keeps the fitted one: no test at all)
            if (k == "urbachExp" && FilmCauchy(m) is { } um) um.Params.Exp.Value = exp0;
            if (k == "urbachTail" && accepted.Contains("urbachExp")) Remove(m, "urbachExp");   // no slope without the tail
            FitSteady(data, m, lmIterations, ct);
            double mse = NcsMse(data, m);
            if (mse <= curMse * (1 + RemoveGate))
            {
                trail.Add($"REMOVED {Label(k)}: without it MSE {mse:0.0} vs {curMse:0.0} (not needed with the others).");
                ladder.Add(new Fs8V2LadderStep { Step = Label(k), MseBefore = curMse, MseAfter = mse, Decision = "REMOVED (Occam: not needed with the others)" });
                accepted.Remove(k);
                // the slope goes with its tail: its own row, or the path title would still list it
                if (k == "urbachTail" && accepted.Remove("urbachExp"))
                    ladder.Add(new Fs8V2LadderStep { Step = Label("urbachExp"), MseBefore = curMse, MseAfter = mse, Decision = "REMOVED (with the tail)" });
                cur = m;
                curMse = mse;
            }
        }
        if (accepted.Count == 0) trail.Add("No complexities: the base model is the answer.");

        // an SiO2-like Cauchy (n(633) in the oxide window) tries the Cauchy_X IR term D·λ²: SiO2's index keeps falling
        // toward its IR phonon bands, which A + B/λ² can't follow across 370-950 nm (PECVD SiO2 90 nm: A B 2.28 -> A B D
        // 1.98; with the Urbach tail 1.70 -> 1.39). Kept only if it cuts the RMSE by 10 %; else the film stays a
        // standard Cauchy (D = 0, off). With D in, the Urbach tail must still earn its place (it can share the misfit).
        if (FilmCauchy(cur) is { } cx && !cx.Params.D.Fit && !ct.IsCancellationRequested)
        {
            double n633 = cx.CalculateOpticalConstants(new[] { 633.0 }).n[0];
            if (n633 >= SiO2LikeN633.Lo && n633 <= SiO2LikeN633.Hi)
            {
                const double DGate = 0.10;
                var m = cur.DeepClone<ModelObject>();
                var p = FilmCauchy(m).Params;
                // D <= 0 only: the IR bands pull n DOWN toward long λ; a positive D is the term soaking up something
                // else (SiO2 on a library GaSb fitted D +0.028)
                double dMax = p.D.Max;
                p.D.Value = 0; p.D.Fit = true; p.CauchyX = true; p.D.Max = 0;
                FitSteady(data, m, lmIterations, ct);
                double mse = NcsMse(data, m);
                double cut = 1 - mse / Math.Max(1e-12, curMse);
                bool keep = cut >= DGate && p.D.Value < -1e-5 && p.D.Value > p.D.Min;
                p.D.Max = dMax;
                bool undetermined = keep && ErrorRatios(data, m)(p.D) < DeterminedRatio && cut < AddGate;   // seen, or needed by the refit
                keep &= !undetermined;
                trail.Add($"{(keep ? "ADDED" : "  try")} Cauchy_X D (SiO2-like film, n(633) {n633:0.000}): fitted D {p.D.Value:G4}, " +
                          $"RMSE {curMse:0.00} -> {mse:0.00} ({Math.Round(-cut * 100):+0;-0;0} %)" +
                          (keep ? "." : undetermined ? " -- error bar too large (not determined): standard Cauchy kept."
                                : $" -- under the {DGate:0%} gate (or at a bound): standard Cauchy kept."));
                ladder.Add(new Fs8V2LadderStep
                {
                    Step = "Cauchy_X D", Seed = "0", Fitted = $"{p.D.Value:G4}", MseBefore = curMse, MseAfter = mse,
                    Decision = keep ? $"ADDED (RMSE {Math.Round(-cut * 100):+0;-0;0} %)"
                        : undetermined ? $"rejected: error bar over 1/{DeterminedRatio:0} of the value (not determined), standard Cauchy"
                        : $"rejected: RMSE {Math.Round(-cut * 100):+0;-0;0} % (gate -{DGate * 100:0} %), standard Cauchy",
                });
                if (keep)
                {
                    p.D.Max = 0;   // and stays there: the refits below (C term, the tail's Occam, the final fit) must not turn D positive
                    cur = m;
                    curMse = mse;
                    if (accepted.Contains("urbachTail"))
                    {
                        var r = cur.DeepClone<ModelObject>();
                        Remove(r, "urbachTail", grade);
                        Remove(r, "urbachExp");
                        FitSteady(data, r, lmIterations, ct);
                        double rm = NcsMse(data, r);
                        if (rm <= curMse * (1 + RemoveGate))
                        {
                            trail.Add($"REMOVED {Label("urbachTail")}: with D in, without it RMSE {rm:0.00} vs {curMse:0.00} (not needed).");
                            ladder.Add(new Fs8V2LadderStep { Step = Label("urbachTail"), MseBefore = curMse, MseAfter = rm, Decision = "REMOVED (Occam: not needed with D)" });
                            accepted.Remove("urbachTail");
                            if (accepted.Remove("urbachExp"))
                                ladder.Add(new Fs8V2LadderStep { Step = Label("urbachExp"), MseBefore = curMse, MseAfter = rm, Decision = "REMOVED (with the tail)" });
                            cur = r;
                            curMse = rm;
                        }
                    }
                }
            }
        }

        // last: the Cauchy C term (dispersion curvature) -- kept only if it cuts the RMSE by 20 %, else C = 0, off
        if (FilmCauchy(cur) is { } cauchy && !cauchy.Params.C.Fit && !ct.IsCancellationRequested)
        {
            const double CGate = 0.20;
            var m = cur.DeepClone<ModelObject>();
            var c = FilmCauchy(m).Params.C;
            double seed = c.Value;
            c.Fit = true;
            FitSteady(data, m, lmIterations, ct);
            double mse = NcsMse(data, m);
            double cut = 1 - mse / Math.Max(1e-12, curMse);
            bool keep = cut >= CGate;
            bool undetermined = keep && ErrorRatios(data, m)(c) < DeterminedRatio && cut < AddGate;   // seen, or needed by the refit
            keep &= !undetermined;
            trail.Add($"{(keep ? "ADDED" : "  try")} Cauchy C: fitted {c.Value:G4}, RMSE {curMse:0.00} -> {mse:0.00} ({Math.Round(-cut * 100):+0;-0;0} %)" +
                      (keep ? "." : undetermined ? " -- error bar too large (not determined), C stays 0." : " -- under the 20 % gate, C stays 0."));
            ladder.Add(new Fs8V2LadderStep
            {
                Step = "Cauchy C", Seed = $"{seed:G4}", Fitted = $"{c.Value:G4}", MseBefore = curMse, MseAfter = mse,
                Decision = keep ? $"ADDED (RMSE {Math.Round(-cut * 100):+0;-0;0} %)"
                    : undetermined ? $"rejected: error bar over 1/{DeterminedRatio:0} of the value (not determined), C off"
                    : $"rejected: RMSE {Math.Round(-cut * 100):+0;-0;0} % (gate -20 %), C off",
            });
            if (keep)
            {
                cur = m;
                curMse = mse;
            }
        }

        // unphysical oscillators (needles, off-spectrum, ~zero / huge amplitude) go at the END, on the converged model: they
        // only trade off (user rule). Not on the base fit: a TCO's Tauc-Lorentz can pass through Br 1e-4 there and is a
        // real band once the ladder has refitted it (ITO 184 nm: removed at the base, the TCO fell from 3.5 to 125)
        (cur, curMse) = PinSubSpectrumEg(data, cur, curMse, lmIterations, trail, ladder, ct);
        (cur, curMse) = FixLosslessDrude(data, cur, curMse, lmIterations, trail, ladder, ct);
        (cur, curMse) = PruneUnphysicalOscillators(data, cur, curMse, lmIterations, trail, ladder, ct);
        (cur, curMse) = PruneInsensitiveOscillators(data, cur, curMse, lmIterations, trail, ladder, ct);
        (cur, curMse) = PinSubSpectrumEg(data, cur, curMse, lmIterations, trail, ladder, ct);   // a prune refit can move it
        return (cur, baseMse, curMse);
    }

    /// <summary>Unphysical-oscillator limits (user rules): a broadening this narrow is a needle no LED can resolve (an FS-8
    /// LED is ~0.1-0.2 eV wide); a Lorentz/Gaussian above this amplitude is far outside anything real (training: 0-30); an
    /// oscillator changing eps by less than this anywhere in the measured range is switched off in all but name.</summary>
    public const double NeedleBrEv = 0.02, VeryHighAmp = 100, InvisibleDeltaEps = 0.01;

    /// <summary>
    /// Turns off every fitted oscillator that is unphysical (user rules): a needle (Br &lt; <see cref="NeedleBrEv"/>), a
    /// Lorentz/Gaussian whose whole band (En ± 3 Br) lies outside the measured LED range, one with ~zero amplitude (changes
    /// eps by less than <see cref="InvisibleDeltaEps"/> in range) or a very high one (at its upper bound, or a
    /// Lorentz/Gaussian above <see cref="VeryHighAmp"/>). Such terms only trade off against the others (correlation) and
    /// are removed immediately -- no RMSE vote -- then the model is refitted to steady state so the rest take over,
    /// and the check repeats. Drude terms (no centre; see <see cref="FixLosslessDrude"/>) and fixed (user-defined)
    /// materials are left alone, and a material without a Drude keeps its last oscillator.
    /// </summary>
    private static (ModelObject Model, double Mse) PruneUnphysicalOscillators(EllipsometryData data, ModelObject cur, double curMse,
        int lmIterations, List<string> trail, List<Fs8V2LadderStep> ladder, CancellationToken ct)
    {
        const double HcEvNm = 1239.84193;
        double eMin = HcEvNm / data.Wavelengths.Max(), eMax = HcEvNm / data.Wavelengths.Min();
        var grid = Enumerable.Range(0, 101).Select(i => eMin + i * (eMax - eMin) / 100).ToArray();
        while (!ct.IsCancellationRequested)
        {
            string why = null, where = null;
            int li = -1, oi = -1;
            for (int l = 0; l < cur.Layers.Count && why == null; l++)
            {
                if (cur.Layers[l].IsSubstrate) continue;
                var mat = cur.Layers[l].Material is GradedModel g ? g.Inner : cur.Layers[l].Material;
                if (mat is not OscillatorModel om) continue;
                var oscs = om.Params.Oscillators;
                bool hasDrude = oscs.Any(o => o.Enabled && o is Model.Oscillators.DrudeOscillator);
                int others = oscs.Count(o => o.Enabled && o is not Model.Oscillators.DrudeOscillator);
                for (int o = 0; o < oscs.Count && why == null; o++)
                {
                    var (amp, br, en, isPeak) = oscs[o] switch
                    {
                        Model.Oscillators.LorentzOscillator x when x.Enabled => (x.Amp, x.Br, x.En, true),
                        Model.Oscillators.GaussianOscillator x when x.Enabled => (x.Amp, x.Br, x.En, true),
                        Model.Oscillators.TaucLorentzOscillator x when x.Enabled => (x.Amp, x.Br, x.En, false),
                        _ => (null, null, null, false),
                    };
                    if (amp == null || !amp.Fit || (!hasDrude && others <= 1)) continue;
                    double dEps = grid.Max(e => { var (d1, d2) = oscs[o].EvaluateEpsilon(e); return Math.Max(Math.Abs(d1), Math.Abs(d2)); });
                    why = br.Value < NeedleBrEv ? $"needle broadening Br {br.Value:G3} eV (< {NeedleBrEv} eV) at En {en.Value:0.##} eV, Amp {amp.Value:G3}"
                        : isPeak && en.Value - 3 * br.Value > eMax ? $"centre En {en.Value:0.##} eV (Br {br.Value:0.##}) far above the measured {eMin:0.##}-{eMax:0.##} eV"
                        : isPeak && en.Value + 3 * br.Value < eMin ? $"centre En {en.Value:0.##} eV (Br {br.Value:0.##}) far below the measured {eMin:0.##}-{eMax:0.##} eV"
                        : amp.Value >= amp.Max - 1e-3 * (amp.Max - amp.Min) ? $"amplitude {amp.Value:G3} at its upper bound"
                        : isPeak && amp.Value > VeryHighAmp ? $"amplitude {amp.Value:G3} (> {VeryHighAmp})"
                        : !(dEps >= InvisibleDeltaEps) ? $"~zero amplitude (changes eps by {dEps:G2} in range)"
                        : null;
                    if (why != null) { li = l; oi = o; where = $"{oscs[o].Type} {o} on {cur.Layers[l].Name}"; }
                }
            }
            if (why == null) break;
            var m = cur.DeepClone<ModelObject>();
            string pole = RemoveOscillator(m, li, oi, eMin, eMax);
            FitSteady(data, m, lmIterations, ct);
            pole = PoleFitted(m, li, pole);
            double mse = NcsMse(data, m);
            trail.Add($"REMOVED unphysical {where}: {why};{pole} refitted, RMSE {curMse:0.00} -> {mse:0.00}.");
            ladder.Add(new Fs8V2LadderStep
            {
                Step = "Unphysical oscillator", Seed = where, Fitted = why, MseBefore = curMse, MseAfter = mse,
                Decision = pole.Length > 0 ? "REMOVED (unphysical; UV pole amplitude instead)" : "REMOVED (unphysical; refitted without it)",
            });
            (cur, curMse) = (m, mse);
        }
        return (cur, curMse);
    }

    /// <summary>Restart value of a lossless Drude's broadening (eV): a typical metal damping.</summary>
    public const double DrudeBrSeedEv = 0.5;

    /// <summary>
    /// A Drude whose broadening collapsed under <see cref="NeedleBrEv"/> has no damping: it absorbs nothing and is just a
    /// pole at 0 eV (user: "that looks like a pole"), with an oscillator at or below the low-energy edge doing the
    /// damping (TiN 5.9 nm on 1 um SiO2: Drude Br 1e-4 + a Lorentz at 0.98 eV). Removing it loses its eps1 (RMSE 3.2
    /// -> 299), and restarting Br just walks back to the floor. So it becomes what it is: the background IR pole
    /// (IRAmp/(0.001^2 - E^2) = -Ep^2/E^2, IRAmp = Ep^2, fitted). The alternative -- Br restarted at
    /// <see cref="DrudeBrSeedEv"/> with a NeedleBrEv floor and the low-energy peak removed (when within 0.5 eV of the
    /// edge or below it) -- is kept instead when it fits better. No RMSE vote: a lossless Drude is unphysical.
    /// </summary>
    private static (ModelObject Model, double Mse) FixLosslessDrude(EllipsometryData data, ModelObject cur, double curMse,
        int lmIterations, List<string> trail, List<Fs8V2LadderStep> ladder, CancellationToken ct)
    {
        double eMin = 1239.84193 / data.Wavelengths.Max();
        for (int l = 0; l < cur.Layers.Count; l++)
        {
            if (cur.Layers[l].IsSubstrate) continue;
            if ((cur.Layers[l].Material is GradedModel g ? g.Inner : cur.Layers[l].Material) is not OscillatorModel om) continue;
            int di = om.Params.Oscillators.FindIndex(o => o.Enabled && o is Model.Oscillators.DrudeOscillator d && d.Br.Fit && d.Br.Value < NeedleBrEv);
            if (di < 0) continue;
            double oldBr = ((Model.Oscillators.DrudeOscillator)om.Params.Oscillators[di]).Br.Value;

            ModelObject ToPole(out string what)
            {
                what = null;
                var m = cur.DeepClone<ModelObject>();
                var mm = OscModel(m, l);
                var dr = (Model.Oscillators.DrudeOscillator)mm.Params.Oscillators[di];
                var ir = mm.Params.Background.IRAmp;
                if (ir.Fit || ir.Value != 0) return null;   // already has an IR pole
                double amp = dr.Ep.Value * dr.Ep.Value;
                ir.Max = Math.Max(ir.Max, 4 * amp);
                ir.Value = amp;
                ir.Fit = true;
                mm.Params.Oscillators.RemoveAt(di);
                what = $"converted to the IR pole (IRAmp = Ep^2 = {amp:0.##})";
                FitSteady(data, m, lmIterations, ct);
                return m;
            }

            ModelObject Reseed(out string what)
            {
                var m = cur.DeepClone<ModelObject>();
                var oscs = OscModel(m, l).Params.Oscillators;
                var dr = (Model.Oscillators.DrudeOscillator)oscs[di];
                dr.Br.Min = Math.Max(dr.Br.Min, NeedleBrEv);
                dr.Br.Value = Math.Max(DrudeBrSeedEv, dr.Br.Min);
                int low = -1;
                double lowEn = double.MaxValue;
                for (int o = 0; o < oscs.Count; o++)
                {
                    double en = oscs[o] switch
                    {
                        Model.Oscillators.LorentzOscillator x when x.Enabled => x.En.Value,
                        Model.Oscillators.GaussianOscillator x when x.Enabled => x.En.Value,
                        _ => double.MaxValue,
                    };
                    if (en < lowEn) { lowEn = en; low = o; }
                }
                what = $"Br restarted at {dr.Br.Value:0.##} eV (floor {dr.Br.Min:0.##})";
                if (low >= 0 && lowEn <= eMin + 0.5)
                {
                    what += $", the {oscs[low].Type} at {lowEn:0.##} eV removed";
                    oscs.RemoveAt(low);
                }
                FitSteady(data, m, lmIterations, ct);
                return m;
            }

            var a = ToPole(out string whatA);
            var b = Reseed(out string whatB);
            double ma = a == null ? double.PositiveInfinity : NcsMse(data, a), mb = NcsMse(data, b);
            var (best, mse, what) = ma <= mb ? (a, ma, whatA) : (b, mb, whatB);
            if (a != null) what += $" (other option: {(ma <= mb ? whatB : whatA)}, RMSE {Math.Max(ma, mb):0.00})";
            string where = $"Drude on {cur.Layers[l].Name}";
            trail.Add($"Lossless Drude ({where}: Br {oldBr:G2} eV, a pole at 0 eV): {what}; refitted, RMSE {curMse:0.00} -> {mse:0.00}.");
            ladder.Add(new Fs8V2LadderStep
            {
                Step = "Lossless Drude", Seed = where, Fitted = what, MseBefore = curMse, MseAfter = mse,
                Decision = ma <= mb ? "CONVERTED to the IR pole" : "FIXED (Drude broadening restarted with a floor)",
            });
            (cur, curMse) = (best, mse);
        }
        return (cur, curMse);
    }

    /// <summary>A fitted Tauc-Lorentz Eg below the measured range is pinned this far below the lowest measured photon
    /// energy (user rule).</summary>
    public const double EgBelowSpectrumEv = 0.5;

    /// <summary>A sub-spectrum Eg stays free when the free fit's RMSE is this much below the pinned one (the add gate).</summary>
    public const double EgFreeGate = 0.25;   // 0.1 cut off absorption the long-wavelength LEDs saw (ZnO 1.00 -> 1.71)

    /// <summary>
    /// User rule: a fitted Tauc-Lorentz Eg that lands below the measured spectrum (under the lowest photon energy) is
    /// fixed at a value outside the spectrum — <see cref="EgBelowSpectrumEv"/> below its low-energy edge — instead of
    /// staying free: the data has no onset to see there, so the free Eg only trades off against Amp/Br/En. Refitted to
    /// steady state. Unless the free Eg earns its place like any added parameter: when the free fit is better by the add
    /// gate (RMSE 25 % lower than pinned) the data does see the edge, and Eg stays free (user: 2L-07 a-Si went
    /// 4.67 -> 11.46 pinned).
    /// </summary>
    private static (ModelObject Model, double Mse) PinSubSpectrumEg(EllipsometryData data, ModelObject cur, double curMse,
        int lmIterations, List<string> trail, List<Fs8V2LadderStep> ladder, CancellationToken ct)
    {
        double eMin = 1239.84193 / data.Wavelengths.Max();
        double pin = Math.Round(eMin - EgBelowSpectrumEv, 2);
        var m = cur.DeepClone<ModelObject>();
        var pinned = new List<string>();
        foreach (var layer in m.Layers)
        {
            if (layer.IsSubstrate) continue;
            if ((layer.Material is GradedModel g ? g.Inner : layer.Material) is not OscillatorModel om) continue;
            foreach (var tl in om.Params.Oscillators.OfType<Model.Oscillators.TaucLorentzOscillator>())
            {
                if (!tl.Enabled || !tl.Eg.Fit || !(tl.Eg.Value < eMin)) continue;
                pinned.Add($"{layer.Name}: Eg {tl.Eg.Value:0.##} eV");
                tl.Eg.Value = Math.Clamp(pin, tl.Eg.Min, tl.Eg.Max);
                tl.Eg.Fit = false;
            }
        }

        if (pinned.Count == 0) return (cur, curMse);
        FitSteady(data, m, lmIterations, ct);
        double mse = NcsMse(data, m);
        if (curMse <= (1 - EgFreeGate) * mse)
        {
            trail.Add($"Eg below the spectrum ({string.Join("; ", pinned)}; spectrum starts at {eMin:0.##} eV): kept free -- " +
                      $"fixing it at {pin:0.##} eV would raise the RMSE {curMse:0.00} -> {mse:0.00}.");
            ladder.Add(new Fs8V2LadderStep
            {
                Step = "Eg below spectrum", Seed = string.Join("; ", pinned), MseBefore = curMse, MseAfter = mse,
                Decision = $"KEPT FREE (fixing it costs over {EgFreeGate:P0})",
            });
            return (cur, curMse);
        }
        trail.Add($"Eg below the spectrum ({string.Join("; ", pinned)}; spectrum starts at {eMin:0.##} eV): fixed at {pin:0.##} eV, refitted, RMSE {curMse:0.00} -> {mse:0.00}.");
        ladder.Add(new Fs8V2LadderStep
        {
            Step = "Eg below spectrum", Seed = string.Join("; ", pinned), MseBefore = curMse, MseAfter = mse,
            Decision = $"FIXED at {pin:0.##} eV (outside the spectrum)",
        });
        return (m, mse);
    }

    private static OscillatorModel OscModel(ModelObject m, int li) =>
        (OscillatorModel)(m.Layers[li].Material is GradedModel g ? g.Inner : m.Layers[li].Material);

    /// <summary>
    /// Removes oscillator <paramref name="oi"/> of layer <paramref name="li"/> (not refitted). A band ABOVE the measured
    /// range only bends eps1 there (a needle TL in the UV acts as a Sellmeier pole: ITO's TCO fit needs it) -- the
    /// background UV pole takes that over: its energy (from the band's, kept above the range) and amplitude fitted -- two
    /// parameters for the oscillator's three or four, no broadening -- the amplitude seeded to the removed term's
    /// mid-range eps1. At the standard fixed 11 eV the ITO TCO ended at 15.4 (its band is at 6.3 eV). Returns the trail
    /// text for the pole ("" when none).
    /// </summary>
    private static string RemoveOscillator(ModelObject m, int li, int oi, double eMin, double eMax)
    {
        var mm = OscModel(m, li);
        var gone = mm.Params.Oscillators[oi];
        mm.Params.Oscillators.RemoveAt(oi);
        var bg = mm.Params.Background;
        double gEn = gone switch
        {
            Model.Oscillators.LorentzOscillator x => x.En.Value, Model.Oscillators.GaussianOscillator x => x.En.Value,
            Model.Oscillators.TaucLorentzOscillator x => x.En.Value, _ => double.NaN,
        };
        if (!(gEn > eMax && !bg.UVAmp.Fit && bg.UVAmp.Value == 0 && !bg.UVEn.Fit)) return "";
        double eMid = 0.5 * (eMin + eMax);
        SetBounded(bg.UVEn, Math.Clamp(gEn, eMax + 0.5, 15), eMax + 0.5, 15);
        double seed = gone.EvaluateEpsilon(eMid).de1 * (bg.UVEn.Value * bg.UVEn.Value - eMid * eMid);
        SetBounded(bg.UVAmp, Math.Clamp(seed, 0, bg.UVAmp.Max), 0, bg.UVAmp.Max);
        return $" a UV pole (seeded at {bg.UVEn.Value:0.##} eV; energy + amplitude fitted) takes over its eps1;";
    }

    private static string PoleFitted(ModelObject m, int li, string pole)
    {
        if (pole.Length == 0) return pole;
        var bg = OscModel(m, li).Params.Background;
        return pole.Replace("fitted) takes", $"fitted: {bg.UVEn.Value:0.##} eV, Amp {bg.UVAmp.Value:G3}) takes");
    }

    /// <summary>An insensitive oscillator may go when the model without it fits within this much of the RMSE with it
    /// (user rule, option A: looser than the 5 % remove gate, since the data already can't see any of its parameters).</summary>
    public static double InsensitiveOscTolerance = 0.20;

    /// <summary>Amplitude ramp for removing an insensitive oscillator when direct removal lands outside the tolerance.</summary>
    private static readonly double[] AmpRamp = { 0.7, 0.5, 0.3, 0.15, 0.05 };

    /// <summary>
    /// User rules for oscillators the data can't see. An oscillator stays (all parameters free) when ANY of its fitted
    /// parameters is determined (|value| >= <see cref="DeterminedRatio"/> x its 90 % error bar). When NONE is (Amp, En,
    /// Br, and Eg when fitted), it is tested for removal: first directly (removed + refitted to steady state); if that
    /// lands outside <see cref="InsensitiveOscTolerance"/> of the current RMSE, the LM may have jumped into another
    /// minimum, so the amplitude is stepped down instead (<see cref="AmpRamp"/>; that oscillator frozen, everything else
    /// refitted from the previous step, so the rest of the model -- neighbouring oscillators too, which is the "combine
    /// with another oscillator" test -- adapts gradually), aborted as soon as a step leaves the tolerance, and finished
    /// with the oscillator removed and a full refit. Kept within the tolerance, else the oscillator stays. One at a time
    /// (the least determined first), repeated until none goes. Every oscillator type is judged the same way (user rule),
    /// the Drude too -- a TCO's Drude and Tauc-Lorentz, a metal's Drude and Lorentzes, each on its own; a Drude's
    /// strength (the ramped parameter) is its Ep. A material keeps at least one oscillator, and fixed materials (nothing
    /// fitted) are left alone. A TCO or metal that loses its Drude is then no longer its class (the identity check after
    /// the ladder), and the plain Tauc-Lorentz path stands for it.
    /// </summary>
    private static (ModelObject Model, double Mse) PruneInsensitiveOscillators(EllipsometryData data, ModelObject cur, double curMse,
        int lmIterations, List<string> trail, List<Fs8V2LadderStep> ladder, CancellationToken ct)
    {
        const double HcEvNm = 1239.84193;
        double eMin = HcEvNm / data.Wavelengths.Max(), eMax = HcEvNm / data.Wavelengths.Min();
        var rejected = new HashSet<(int, int)>();   // tested and kept: not re-tested (indices shift only on a removal)
        while (!ct.IsCancellationRequested)
        {
            var ratios = ErrorRatios(data, cur);
            var cands = new List<(int Li, int Oi, double Best, string Text)>();
            for (int l = 0; l < cur.Layers.Count; l++)
            {
                if (cur.Layers[l].IsSubstrate) continue;
                var mat = cur.Layers[l].Material is GradedModel g ? g.Inner : cur.Layers[l].Material;
                if (mat is not OscillatorModel om) continue;
                var oscs = om.Params.Oscillators;
                int enabled = oscs.Count(o => o.Enabled);
                for (int o = 0; o < oscs.Count; o++)
                {
                    if (!oscs[o].Enabled || enabled <= 1 || rejected.Contains((l, o))) continue;
                    var fitted = oscs[o].Parameters.Where(p => p.Fit).ToList();
                    if (fitted.Count == 0) continue;
                    double best = fitted.Max(p => ratios(p));
                    if (best < DeterminedRatio)
                        cands.Add((l, o, best, $"{oscs[o].Type} {o} on {cur.Layers[l].Name} (" +
                            string.Join(", ", fitted.Select(p => $"{p.Name} {p.Value:G3}, {ratios(p):0.0}x its error bar")) + ")"));
                }
            }
            if (cands.Count == 0) break;
            var c = cands.OrderBy(x => x.Best).First();
            double limit = curMse * (1 + InsensitiveOscTolerance);

            // 1) direct removal
            var m = cur.DeepClone<ModelObject>();
            string pole = RemoveOscillator(m, c.Li, c.Oi, eMin, eMax);
            FitSteady(data, m, lmIterations, ct);
            double mse = NcsMse(data, m);
            string how = "removed directly";
            // 2) outside the tolerance: step the amplitude down instead, the oscillator frozen, the rest following
            if (!(mse <= limit) && !ct.IsCancellationRequested
                && cur.DeepClone<ModelObject>() is var r && OscModel(r, c.Li).Params.Oscillators[c.Oi] is var osc
                && osc.Parameters.FirstOrDefault(p => p.Name is "Amp" or "Ep") is { } amp)   // a Drude's strength is its Ep
            {
                foreach (var p in osc.Parameters) p.Fit = false;
                double amp0 = amp.Value, rm = double.NaN;
                bool aborted = false;
                foreach (var f in AmpRamp)
                {
                    amp.Value = amp0 * f;
                    FitSteady(data, r, lmIterations, ct);
                    rm = NcsMse(data, r);
                    if (!(rm <= limit) || ct.IsCancellationRequested) { aborted = true; break; }
                }
                if (!aborted)
                {
                    string rp = RemoveOscillator(r, c.Li, c.Oi, eMin, eMax);
                    FitSteady(data, r, lmIterations, ct);
                    rm = NcsMse(data, r);
                    if (rm < mse) { (m, mse, pole) = (r, rm, rp); how = "amplitude stepped down to 0"; }
                }
                else how = $"removed directly; the amplitude ramp left the tolerance at RMSE {rm:0.00}";
            }
            pole = PoleFitted(m, c.Li, pole);
            bool take = mse <= limit;
            trail.Add($"{(take ? "REMOVED" : "  kept")} insensitive {c.Text}: no parameter determined; {how},{pole} " +
                      $"RMSE {curMse:0.00} -> {mse:0.00} (tolerance +{InsensitiveOscTolerance:0%})" + (take ? "." : " -- needed, kept."));
            ladder.Add(new Fs8V2LadderStep
            {
                Step = "Insensitive oscillator", Seed = c.Text, Fitted = how, MseBefore = curMse, MseAfter = mse,
                Decision = take ? $"REMOVED (within +{InsensitiveOscTolerance:0%})" : $"kept (RMSE +{Math.Round((mse / curMse - 1) * 100)} % without it)",
            });
            if (take) { (cur, curMse) = (m, mse); rejected.Clear(); }
            else rejected.Add((c.Li, c.Oi));
        }
        return (cur, curMse);
    }

    /// <summary>Second-Lorentz seeds (En eV, Br eV) at Amp 4 -- every NbTiN start converged to the same minimum.</summary>
    private static readonly (double En, double Br)[] SecondLorentzSeeds =
        { (1.3, 0.8), (1.3, 2.0), (2.0, 0.8), (2.0, 2.0), (3.0, 0.8), (3.0, 2.0), (4.0, 0.8), (4.0, 2.0), (5.0, 0.8), (5.0, 2.0) };

    /// <summary>Second-Lorentz seed amplitudes: a weak band too (TiN 9.4 nm: Amp 0.3, not reached from 4 once bounded).</summary>
    private static readonly double[] SecondLorentzAmps = { 0.5, 4.0 };

    /// <summary>
    /// A metal layer fitted as Drude + ONE Lorentz (the network's 0/1 L2_on switch said off: a hard threshold on one
    /// output, so a wrong "off" means the structure is never tried) gets a second Lorentz from several seeds, all
    /// parameters free, LM to steady state FROM the current fit -- the metal thickness starts where it is (from 3x it a
    /// 9.4 nm TiN wandered to 40 nm). Kept when it cuts the RMSE by 25 % (the complexity gate). NbTiN 6.8 nm on 106 nm
    /// SiO2: 8.2 -> 0.35 (the user's own Drude + 2 Lorentz 0.66); TiN 9.4 nm 3.25 -> 0.97 at 10.3 nm. Fixed (user-defined)
    /// metals are left alone.
    /// </summary>
    private static (ModelObject Model, double Mse) TrySecondLorentz(EllipsometryData data, ModelObject cur, double curMse,
        int lmIterations, List<string> trail, List<Fs8V2LadderStep> ladder, CancellationToken ct, bool substrate = false)
    {
        const double Gate = 0.25;
        static bool OneLorentzMetal(LayerModel l) => l.Material is OscillatorModel o
            && o.Params.Oscillators.Any(x => x is Model.Oscillators.DrudeOscillator)
            && o.Params.Oscillators.OfType<Model.Oscillators.LorentzOscillator>().Count() == 1
            && o.Params.Oscillators.OfType<Model.Oscillators.LorentzOscillator>().First().Amp.Fit;
        for (int li = 0; li < cur.Layers.Count && !ct.IsCancellationRequested; li++)
        {
            if (cur.Layers[li].IsSubstrate != substrate || !OneLorentzMetal(cur.Layers[li])) continue;
            int idx = li;
            var tries = SecondLorentzSeeds.SelectMany(sd => SecondLorentzAmps.Select(a => (sd.En, sd.Br, Amp: a)))
                .AsParallel().WithCancellation(ct).Select(sd =>
            {
                var m = cur.DeepClone<ModelObject>();
                var l2 = new Model.Oscillators.LorentzOscillator(sd.Amp, sd.Br, sd.En, enabled: true);
                // physical bounds (training's L2 ranges, widened): unbounded, En ran to 0 eV with Br 18.7 eV -- a second
                // Drude -- and let a 100 nm "metal on glass" mimic bulk Cu
                SetBounded(l2.Amp, sd.Amp, 0, 60);
                SetBounded(l2.En, sd.En, 0.5, 8);
                SetBounded(l2.Br, sd.Br, 0.1, 6);
                ((OscillatorModel)m.Layers[idx].Material).Params.Oscillators.Add(l2);
                FitSteady(data, m, lmIterations, ct);
                return (Seed: sd, Model: m, Mse: NcsMse(data, m));
            }).Where(x => double.IsFinite(x.Mse)).ToList();
            if (tries.Count == 0) continue;
            static bool AtB(Parameter q) => q.Value <= q.Min + 1e-3 * (q.Max - q.Min) || q.Value >= q.Max - 1e-3 * (q.Max - q.Min);
            Model.Oscillators.LorentzOscillator L2(ModelObject m) =>
                ((OscillatorModel)m.Layers[idx].Material).Params.Oscillators.OfType<Model.Oscillators.LorentzOscillator>().Last();
            bool Bound(ModelObject m) { var q = L2(m); return AtB(q.En) || AtB(q.Br) || AtB(q.Amp); }
            // the best seed that did not run into a bound (else the best one, reported as rejected)
            var best = tries.Where(x => !Bound(x.Model)).OrderBy(x => x.Mse).Concat(tries.OrderBy(x => x.Mse)).First();
            double cut = 1 - best.Mse / Math.Max(1e-12, curMse);
            var l2f = L2(best.Model);
            bool atBound = Bound(best.Model);
            bool keep = cut >= Gate && !atBound;
            string fitted = $"Amp {l2f.Amp.Value:0.##}, En {l2f.En.Value:0.##} eV, Br {l2f.Br.Value:0.##} eV; {ThicknessText(best.Model)}";
            trail.Add($"{(keep ? "ADDED" : "  try")} second Lorentz on {cur.Layers[idx].Name} (best of {tries.Count} seeds, from En {best.Seed.En} Br {best.Seed.Br}): " +
                      $"{fitted}, RMSE {curMse:0.00} -> {best.Mse:0.00} ({Math.Round(-cut * 100):+0;-0;0} %)" + (keep ? "." : atBound ? " -- at a bound: not kept." : $" -- under the {Gate:0%} gate."));
            ladder.Add(new Fs8V2LadderStep
            {
                Step = "Second Lorentz", Seed = $"En {best.Seed.En} eV, Br {best.Seed.Br} eV", Fitted = fitted,
                MseBefore = curMse, MseAfter = best.Mse,
                Decision = keep ? $"ADDED (RMSE {Math.Round(-cut * 100):+0;-0;0} %)" : atBound ? "rejected: value at a bound"
                    : $"rejected: RMSE {Math.Round(-cut * 100):+0;-0;0} % (gate -{Gate * 100:0} %)",
            });
            if (keep) { cur = best.Model; curMse = best.Mse; }
        }
        return (cur, curMse);
    }

    /// <summary>
    /// LM to steady state: repeated passes until a pass improves the RMSE by less than 0.5 % (at most 8). One pass
    /// is not enough when parameters are correlated (a TL's Einf/Amp/En/Br): AlN + roughness went 3.34 -> 3.18 ->
    /// 2.94 -> 2.88 over four passes, and the one-pass value made roughness miss its gate.
    /// </summary>
    private static void FitSteady(EllipsometryData data, ModelObject m, int iters, CancellationToken ct)
    {
        double prev = NcsMse(data, m);
        for (int pass = 0; pass < 8 && !ct.IsCancellationRequested; pass++)
        {
            new Optimize(data, m, maxIter: iters).RunFit(gridSearchStart: false);
            double mse = NcsMse(data, m);
            if (!(mse < prev * 0.995)) break;
            prev = mse;
        }
    }

    /// <summary>
    /// Is the fitted model still its class? The Drude classes are told apart by their plasma energy -- metal 4-16 eV,
    /// TCO 0.5-3.5 eV (recipe) -- and a metal is thin (thicker is opaque: no thickness to fit). Allowed: half the
    /// recipe's low end to 1.5x its high end. Null = still the class; else the reason.
    /// </summary>
    private static string IdentityViolation(string cls, ModelObject m, TrainingRecipe recipe) =>
        recipe.Classes.TryGetValue(cls, out var rc) && (rc.Thickness ?? recipe.Thickness) is { } th
            ? LayerIdentity(cls, Film(m), Math.Max(th.UniHi, th.LogHi), recipe) : null;

    /// <summary>One layer of class <paramref name="cls"/> (trained up to <paramref name="dMaxTrained"/> nm): null =
    /// still the class (see <see cref="IdentityViolation"/>); else the reason.</summary>
    private static string LayerIdentity(string cls, LayerModel film, double dMaxTrained, TrainingRecipe recipe)
    {
        if (cls is not ("metal" or "tco") || !recipe.Classes.TryGetValue(cls, out var rc)) return null;
        var mat = film.Material is GradedModel g ? g.Inner : film.Material;
        var drude = (mat as OscillatorModel)?.Params.Oscillators.OfType<Model.Oscillators.DrudeOscillator>().FirstOrDefault(d => d.Enabled);
        // the insensitive-oscillator prune can remove the Drude: without free carriers it is a plain dielectric
        // a lossless Drude converted to the IR pole (FixLosslessDrude) is still the free carriers: Ep = sqrt(IRAmp)
        double irAmp = (mat as OscillatorModel)?.Params.Background.IRAmp is { Fit: true, Value: > 0 } ir ? ir.Value : 0;
        if (drude == null && irAmp == 0 && mat is OscillatorModel) return "no Drude term left (the data could not see one)";
        if ((drude != null || irAmp > 0) && rc.Params.TryGetValue("Ep", out var ep))
        {
            double v = drude?.Ep.Value ?? Math.Sqrt(irAmp);
            if (v < 0.5 * ep.Lo) return $"plasma energy Ep {v:0.00} eV, below {0.5 * ep.Lo:0.0} eV (trained {ep.Lo:0.#}-{ep.Hi:0.#})";
            if (v > 1.5 * ep.Hi) return $"plasma energy Ep {v:0.00} eV, above {1.5 * ep.Hi:0.0} eV (trained {ep.Lo:0.#}-{ep.Hi:0.#})";
        }
        if (cls == "metal")
        {
            double dMax = 1.5 * dMaxTrained;
            if (film.Thickness.Value > dMax) return $"{film.Thickness.Value:0} nm thick, above {dMax:0} nm (trained up to {dMaxTrained:0}; thicker metal is opaque)";
            // trained from 1 nm: a sub-monolayer "metal" is the fit using its Drude + Lorentz as a free perturbation
            // (native oxide 1.5 nm on Si: a 0.1 nm metal with a second Lorentz Amp 25 at RMSE 0.06)
            if (film.Thickness.Value < 0.5) return $"{film.Thickness.Value:0.00} nm thick, below 0.5 nm (trained from 1 nm)";
        }
        return null;
    }

    /// <summary>The film: the top layer that is neither the substrate nor a roughness layer (the native oxide sits
    /// under it). Found by structure, not by name -- the app renames it.</summary>
    public static LayerModel Film(ModelObject m) => m.Layers.Last(l => !l.IsSubstrate && l.Material is not EMAModel { IsRoughness: true });

    /// <summary>Single-pass transmission through every film above the substrate is under 1e-3 at every wavelength.</summary>
    private static bool SubstrateHidden(EllipsometryData data, ModelObject m)
    {
        var wls = data.Wavelengths;
        var absorb = new double[wls.Length];
        // roughness skipped: its EMA's optics come from the layer under it (needs the model context), and it is thin
        foreach (var l in m.Layers.Where(l => !l.IsSubstrate && l.Material is not null and not EMAModel { IsRoughness: true }))
        {
            var (_, k, _) = l.Material.CalculateOpticalConstants(wls);
            for (int w = 0; w < wls.Length; w++) absorb[w] += 4 * Math.PI * k[w] * l.Thickness.Value / wls[w];
        }
        return absorb.All(a => Math.Exp(-a) < 1e-3);
    }

    /// <summary>User rule: a roughness layer that fits thicker than the film under it is not roughness -- it stays off
    /// (TiN 9.4 nm came out as 3.4 nm metal + 6.4 nm roughness).</summary>
    private static bool RoughThickerThanFilm(ModelObject m) =>
        m.Layers.FirstOrDefault(l => l.Material is EMAModel { IsRoughness: true }) is { } r && r.Thickness.Value > Film(m).Thickness.Value;

    /// <summary>A two-layer stack's films: the top (<see cref="Film"/>) and the layer right under it.</summary>
    public static (LayerModel Top, LayerModel Bottom) StackLayers(ModelObject m)
    {
        var top = Film(m);
        int i = m.Layers.IndexOf(top);
        return (top, i > 0 && !m.Layers[i - 1].IsSubstrate ? m.Layers[i - 1] : null);
    }

    /// <summary>The layer the grading complexity goes on: "top" = the film (single film or a stack's top), "bottom" =
    /// a stack's bottom layer, null = none.</summary>
    private static LayerModel GradeFilm(ModelObject m, string grade) => grade switch
    {
        "top" => Film(m),
        "bottom" => StackLayers(m).Bottom,
        _ => null,
    };

    /// <summary>
    /// Is the fitted stack still that stack? Each layer must still be its class (<see cref="LayerIdentity"/>, with the
    /// stack's own thickness range), and both layers must still be there: a layer fitted to under 1 nm leaves a single
    /// film, which the single-film classes already cover at a lower level. Null = still the stack; else the reason.
    /// </summary>
    private static string StackViolation(string stack, ModelObject m, TrainingRecipe recipe)
    {
        if (!recipe.Stacks.TryGetValue(stack, out var rs)) return null;
        var (top, bot) = StackLayers(m);
        foreach (var (layer, rl, pos) in new[] { (top, rs.Top, "top"), (bot, rs.Bottom, "bottom") })
        {
            if (layer == null) return $"no {pos} layer";
            if (layer.Thickness.Value < 1.0) return $"{pos} layer {layer.Thickness.Value:0.00} nm: a single film, not a stack";
            if (rl.Class == null) continue;
            double dMax = rl.Thickness != null ? Math.Max(rl.Thickness.UniHi, rl.Thickness.LogHi)
                : rl.DMax < double.MaxValue ? rl.DMax : Math.Max(recipe.Thickness.UniHi, recipe.Thickness.LogHi);
            if (LayerIdentity(rl.Class, layer, dMax, recipe) is { } why) return $"{pos} layer: {why}";
        }
        return TwoLayerViolation(m);
    }

    /// <summary>The class-free part of <see cref="StackViolation"/> (also for a film refitted on the user's under-layer):
    /// both layers there, each 1 nm or more, and no roughness thicker than the top. Null = still two layers.</summary>
    private static string TwoLayerViolation(ModelObject m)
    {
        var (top, bot) = StackLayers(m);
        foreach (var (layer, pos) in new[] { (top, "top"), (bot, "bottom") })
        {
            if (layer == null) return $"no {pos} layer";
            if (layer.Thickness.Value < 1.0) return $"{pos} layer {layer.Thickness.Value:0.00} nm: a single film, not a stack";
        }
        // roughness thicker than the top layer: the "top layer" is really the single film's surface (HfO2 on Al2O3 with
        // the user's Al2O3: a 3.3 nm top under 9.5 nm roughness, true 12.3 + 2.3)
        if (m.Layers.FirstOrDefault(l => l.Material is EMAModel { IsRoughness: true }) is { } rough
            && rough.Thickness.Value > top.Thickness.Value)
            return $"roughness {rough.Thickness.Value:0.0} nm is thicker than the top layer ({top.Thickness.Value:0.0} nm)";
        return null;
    }

    /// <summary>Fit flags for a stack: both layers' thicknesses, and the TOP layer's training parameters (as
    /// <see cref="PrepareForApp"/> for one film). The under-layer's optical constants stay fixed at the network's
    /// prediction (or its file) -- user rule: under a film only its thickness is determinable.</summary>
    private static void PrepareStackForApp(ModelObject m, RecipeStack rs)
    {
        m.LedCorrectionEnabled = true;
        m.IncludeDepolarization = false;
        foreach (var fp in Optimize.CollectAllParamsForModel(m).Values) fp.Ref.Fit = false;
        var (top, bot) = StackLayers(m);
        foreach (var (layer, rl, pos) in new[] { (top, rs.Top, "top"), (bot, rs.Bottom, "bottom") })
        {
            layer.Name = $"{(rl.Class != null ? ClassName(rl.Class) : rl.Label ?? "Fixed layer")} ({pos}, AI v2)";
            layer.Thickness.Fit = true;
            if (rl.Class != null && pos == "top") FitClassParams(layer, rl.Class);
        }
        if (m.ThicknessNonUniformityEnabled) m.NonUniformityPercent.Fit = true;
    }

    /// <summary>
    /// A picked two-layer stack, refitted with the USER's under-layer: <paramref name="underlayer"/> (a library or saved
    /// layer) replaces the predicted one with its optical constants FIXED -- one measurement can't pin down a buried
    /// layer's optics (user rule). Every thickness pair the stack expert proposed is rebuilt with it and 2-D scanned, the
    /// best few LM-fitted (top optics + both thicknesses), then the complexity ladder runs as in <see cref="Run"/>.
    /// Returns the new path; <paramref name="result"/> is not changed.
    /// </summary>
    public static Fs8V2Path RefitStackWithUnderlayer(EllipsometryData data, Fs8V2Result result, Fs8V2Path path,
        IMaterialModel underlayer, string label, int lmIterations = 25, int lmCandidates = 6,
        Action<string> progress = null, CancellationToken ct = default)
    {
        // (a film refitted on the user's under-layer is two layers too, but no trained stack)
        if (!path.Base.IsStack || !TrainingRecipe.Load().Stacks.TryGetValue(path.Class, out var rs))
            throw new ArgumentException("The path is not a two-layer stack.", nameof(path));
        var meta = Experts(result.Substrate).Meta;
        var floor = meta["complexity_floor"]?.ToObject<Dictionary<string, double>>() ?? new();
        double aoi = meta["aoi_deg"].Value<double>();
        int aIdx = 0;
        for (int i = 1; i < data.AnglesOfIncidence.Count && i < data.N.Count; i++)
            if (Math.Abs(data.AnglesOfIncidence[i] - aoi) < Math.Abs(data.AnglesOfIncidence[aIdx] - aoi)) aIdx = i;
        var depol = data.Depolarization != null && data.Depolarization.Count > aIdx
                    && data.Depolarization[aIdx]?.Length == data.Wavelengths.Length ? data.Depolarization[aIdx] : null;

        ModelObject WithUnderlayer(ModelObject template, double dTop, double dBot)
        {
            var m = template.DeepClone<ModelObject>();
            var (top, bot) = StackLayers(m);
            var mat = underlayer.DeepClone<IMaterialModel>();
            LayerFactory.DisableFits(mat);
            bot.Material = mat;
            PrepareStackForApp(m, rs);   // fit: both thicknesses + the top layer's optics only
            bot.Name = $"{label} (bottom, your layer)";
            top.Thickness.Value = dTop;
            bot.Thickness.Value = dBot;
            return m;
        }

        // thickness pairs: this expert's (top-K x top-K, own top optics), then EVERY stack expert's and every stack pick's
        // fitted pair on this path's model -- with the under-layer given, any expert's pair is a valid start (TiO2 on
        // SiO2: the TL-top expert's pairs were all off, the Cauchy-top expert's were right)
        progress?.Invoke($"Refitting {ClassName(path.Class)} with {label} as the under-layer...");
        var cands = result.Candidates.Where(c => c.Class == path.Class)
            .Select(c => (c.Model, T: c.ThicknessAi, B: c.ThicknessAiBot))
            .Concat(result.Candidates.Where(c => c.IsStack).Select(c => (path.Base.Model, T: c.ThicknessAi, B: c.ThicknessAiBot)))
            .Concat(result.Paths.Where(q => q.Base.IsStack).Select(q => StackLayers(q.Final))
                .Select(l => (path.Base.Model, T: l.Top.Thickness.Value, B: l.Bottom.Thickness.Value)))
            .GroupBy(x => (Math.Round(x.T, 1), Math.Round(x.B, 1))).Select(g => g.First())
            .Select(x =>
            {
                var m = WithUnderlayer(x.Model, x.T, x.B);
                return new Fs8V2Candidate
                {
                    Class = path.Class, Rank = path.Base.Rank, RankBot = path.Base.RankBot, ThicknessAi = x.T, ThicknessAiBot = x.B,
                    Model = m, MseAi = NcsMse(data, m),
                    BottomNote = $"Under-layer: {label}, defined by you -- optical constants fixed, thickness fitted.",
                };
            }).ToList();
        var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };
        Parallel.ForEach(cands, po, c => ScanStack(data, c));
        Parallel.ForEach(cands.OrderBy(c => c.MseScan).Take(lmCandidates), po, c =>
        {
            // to steady state: on a thin top layer thickness and index are strongly correlated, one LM pass stops short
            // (HfO2 12 nm on the user's Al2O3: 0.78 at 16 nm after one pass)
            var fitted = c.Model.DeepClone<ModelObject>();
            FitSteady(data, fitted, lmIterations, ct);
            c.MseFit = NcsMse(data, fitted);
            if (c.MseFit < c.MseScan) c.Model = fitted;
        });
        var best = cands.OrderBy(c => double.IsNaN(c.MseFit) ? c.MseScan : Math.Min(c.MseScan, c.MseFit)).First();

        progress?.Invoke("Checking complexities with your under-layer...");
        var p = new Fs8V2Path { Class = path.Class, Base = best, Level = path.Level };
        p.Trail.Add(best.BottomNote);
        string grade = rs.GradeLayer == "top" ? "top" : null;
        (p.Final, p.MseBase, p.MseFinal) = DecideComplexities(data, best.Model, result.Predicted[path.Class], floor,
            result.FitSubstrateKey ?? result.Substrate, depol, lmIterations, p.Trail, p.Ladder, ct, grade);
        p.Score = p.MseFinal;
        p.NotClass = StackViolation(path.Class, p.Final, TrainingRecipe.Load());
        return p;
    }

    /// <summary>
    /// With the user's under-layer the predicted bottom class no longer matters -- only the TOP layer's type does: every
    /// stack path is refitted with it (<see cref="RefitStackWithUnderlayer"/>) and the pick is made as in <see cref="Run"/>
    /// (the simplest stack stands unless a higher level cuts RMSE + 1 by 35 % per level). TiO2 on the user's
    /// SiO2: a Cauchy top 36, the Tauc-Lorentz top is the one that can follow the UV absorption.
    /// </summary>
    public static Fs8V2Path RefitStacksWithUnderlayer(EllipsometryData data, Fs8V2Result result, IMaterialModel underlayer,
        string label, Action<string> progress = null, CancellationToken ct = default)
    {
        // the fit on the user's substrate carries its own levels (two films on it: their levels + 2)
        var stackMeta = result.Levels == null ? Stacks(result.Substrate).Meta : null;
        int Level(string st) => result.Levels != null && result.Levels.TryGetValue(st, out var l) ? l
            : stackMeta?["class_levels"]?[st]?.Value<int>() ?? 2;
        // trained stacks only: a film already refitted on an under-layer (RefitFilmOnUnderlayer) is no stack class
        var stackClasses = TrainingRecipe.Load().Stacks;
        var refits = result.Paths.Where(p => p.Base.IsStack && stackClasses.ContainsKey(p.Class)).GroupBy(p => p.Class).Select(g => g.First())
            .Select(p => RefitStackWithUnderlayer(data, result, p, underlayer, label, progress: progress, ct: ct)).ToList();
        if (refits.Count == 0) throw new InvalidOperationException("The AI fit has no two-layer stack to refit.");
        var eligible = refits.Where(p => p.NotClass == null).ToList();
        if (eligible.Count == 0) eligible = refits;
        var byLevel = eligible.OrderBy(p => Level(p.Class)).ThenBy(p => p.MseFinal).ToList();
        var pick = byLevel[0];
        foreach (var p in byLevel.Skip(1))
        {
            int climb = Level(p.Class) - Level(pick.Class);
            if (climb > 0 && p.MseFinal + 1.0 <= Math.Pow(1 - 0.35, climb) * (pick.MseFinal + 1.0)) pick = p;
        }
        pick.Trail.Insert(1, "Top layer re-chosen on your under-layer: " + string.Join(", ",
            refits.Select(p => $"{ClassName(p.Class)} {ThicknessText(p.Final)} RMSE {p.MseFinal:0.00}" + (p.NotClass != null ? " (not eligible)" : ""))) + ".");
        return pick;
    }

    /// <summary>|n(top) - n(bottom)| at 633 nm across a picked single film's index grading at or above which the app asks
    /// whether there is an under-layer (user rule, 2026-11-20: an index that changes that much through one film is most
    /// likely two films -- Ta2O5 on SiO2 on an opaque Al came out as one Cauchy with a huge gradient). Any film, high index
    /// included, unlike <see cref="LargeGradientPct"/> (a relative sign the pick itself tests on low-index films only).</summary>
    public static double SecondLayerDeltaN = 0.5;

    /// <summary>A picked single film's index change from its top to its bottom, |n(top) - n(bottom)| at 633 nm; 0 for a
    /// two-layer stack or a film without grading.</summary>
    public static double GradingDeltaN(Fs8V2Path p) =>
        p?.Final == null || p.Base?.IsStack == true ? 0 : GradingDeltaN(p.Final);

    /// <summary>The top film's index change from its top to its bottom, |n(top) - n(bottom)| at 633 nm; 0 without grading.</summary>
    public static double GradingDeltaN(ModelObject m)
    {
        var film = m?.Layers.LastOrDefault(l => !l.IsSubstrate && l.Material is not EMAModel { IsRoughness: true });
        if (film?.Material is not GradedModel { HasVisibleGradient: true } g) return 0;
        var host = g.Inner.CalculateOpticalConstants(new[] { 633.0 }).N[0];
        return Math.Abs(g.InterfaceIndex(host, top: true).Real - g.InterfaceIndex(host, top: false).Real);
    }

    /// <summary>
    /// A picked single film refitted as two layers on the USER's under-layer (the app's prompt when the film's grading
    /// changes its index by <see cref="SecondLayerDeltaN"/> or more). The film's grading goes (it stood in for the second
    /// layer); its roughness, non-uniformity and Urbach tail stay, each tested again by the ladder's Occam pass,
    /// <paramref name="underlayer"/> goes under the film with its optical constants FIXED and its thickness fitted,
    /// and the film's thickness is split between the two: every split is scanned in 2-D, from the film's own optics and from
    /// its top interface's (the part above the under-layer), the best few LM-fitted to steady state, then the complexity
    /// ladder runs on the top film. Works on any substrate, the user's metal included (no stack experts needed).
    /// <paramref name="substrateKey"/>: as the path was fitted ("metal" on the user's substrate, else the result's).
    /// Returns the new path; <paramref name="path"/> is not changed.
    /// </summary>
    public static Fs8V2Path RefitFilmOnUnderlayer(EllipsometryData data, Fs8V2Result result, Fs8V2Path path,
        IMaterialModel underlayer, string label, string substrateKey, int lmIterations = 25, int lmCandidates = 6,
        Action<string> progress = null, CancellationToken ct = default)
    {
        if (path.Base.IsStack) throw new ArgumentException("The path is already a two-layer stack.", nameof(path));
        var meta = Experts(result.Substrate).Meta;
        var floor = meta["complexity_floor"]?.ToObject<Dictionary<string, double>>() ?? new();
        double aoi = meta["aoi_deg"].Value<double>();
        int aIdx = 0;
        for (int i = 1; i < data.AnglesOfIncidence.Count && i < data.N.Count; i++)
            if (Math.Abs(data.AnglesOfIncidence[i] - aoi) < Math.Abs(data.AnglesOfIncidence[aIdx] - aoi)) aIdx = i;
        var depol = data.Depolarization != null && data.Depolarization.Count > aIdx
                    && data.Depolarization[aIdx]?.Length == data.Wavelengths.Length ? data.Depolarization[aIdx] : null;

        var source = path.Final;
        var srcFilm = Film(source);
        double dTot = srcFilm.Thickness.Value;
        var inner = srcFilm.Material is GradedModel g ? g.Inner : srcFilm.Material;
        // starting optics for the film above the under-layer: its own (ungraded), and, for a Cauchy, scaled to its top
        // interface (the under-layer takes the other end of the gradient)
        var optics = new List<IMaterialModel> { inner };
        if (srcFilm.Material is GradedModel { HasVisibleGradient: true } gt && inner is CauchyModel cm)
        {
            double s = gt.InterfaceIndex(new System.Numerics.Complex(1, 0), top: true).Real;
            var scaled = cm.DeepClone<CauchyModel>();
            foreach (var prm in new[] { scaled.Params.A, scaled.Params.B, scaled.Params.C, scaled.Params.D })
                prm.Value = Math.Clamp(prm.Value * s, Math.Min(prm.Min, prm.Max), Math.Max(prm.Min, prm.Max));
            optics.Add(scaled);
        }

        // the single film's roughness, non-uniformity and Urbach tail stay in the start model, and the ladder's Occam pass
        // tests each (left out of its list, they would never be judged). From a complexity-free start the ladder fitted
        // worse: 2L-32 Ta2O5 on SiO2 on Al 61.7 / 75.6 nm at 2.06 became 65.0 / 71.2 nm at 2.26 (a 7.5 % grading taken
        // before the C term), 2L-05 Si3N4 on SiO2 9.65 became 18.63. A Cauchy's C and D start at 0 (the ladder's last
        // steps judge them); a backside stays, the ladder tests it as part of the base model
        var inherited = new List<string>();
        if (source.Layers.Any(l => l.Material is EMAModel { IsRoughness: true })) inherited.Add("roughnessNm");
        if (source.ThicknessNonUniformityEnabled) inherited.Add("nonUniformityPct");
        if (FilmCauchy(source)?.Params is { } sp)
        {
            if (sp.kAmp.Fit) inherited.Add("urbachTail");
            if (sp.Exp.Fit) inherited.Add("urbachExp");
        }
        ModelObject Build(IMaterialModel top, double dTop, double dBot)
        {
            var m = source.DeepClone<ModelObject>();
            var film = Film(m);
            film.Material = top.DeepClone<IMaterialModel>();
            if (film.Material is CauchyModel { Params: var cp })
            {
                cp.C.Value = 0; cp.C.Fit = false;
                cp.D.Value = 0; cp.D.Fit = false;
                cp.CauchyX = false;
            }
            film.Thickness.Value = dTop;
            film.Thickness.Fit = true;
            // the kept roughness gets the stack top's cap, as one the ladder adds (Add)
            if (m.Layers.FirstOrDefault(l => l.Material is EMAModel { IsRoughness: true }) is { } rough)
                SetBounded(rough.Thickness, rough.Thickness.Value, 0, Math.Clamp(StackRoughnessFrac * dTop, 0.5, 25));
            var mat = underlayer.DeepClone<IMaterialModel>();
            LayerFactory.DisableFits(mat);
            var bot = LayerFactory.CreateFilm(mat, 1, label, dBot);
            bot.Name = $"{label} (bottom, your layer)";
            bot.Thickness.Fit = true;
            m.Layers.Insert(m.Layers.IndexOf(film), bot);
            LayerFactory.RecalculateLayerIndices(m);
            return m;
        }

        progress?.Invoke($"Refitting as two layers with {label} as the under-layer...");
        var cands = new List<Fs8V2Candidate>();
        foreach (var top in optics)
            foreach (double scale in new[] { 0.85, 1.0, 1.15 })
                for (int i = 1; i <= 9; i++)
                {
                    double dT = Math.Max(0.5, scale * dTot * (1 - i / 10.0)), dB = Math.Max(0.5, scale * dTot * i / 10.0);
                    var m = Build(top, dT, dB);
                    cands.Add(new Fs8V2Candidate
                    {
                        Class = path.Class, Rank = path.Base.Rank, ThicknessAi = dT, ThicknessAiBot = dB, Model = m, MseAi = NcsMse(data, m),
                        BottomNote = $"Under-layer: {label}, defined by you -- optical constants fixed, thickness fitted.",
                    });
                }
        var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };
        Parallel.ForEach(cands, po, c => ScanStack(data, c));
        Parallel.ForEach(cands.OrderBy(c => c.MseScan).Take(lmCandidates), po, c =>
        {
            var fitted = c.Model.DeepClone<ModelObject>();
            FitSteady(data, fitted, lmIterations, ct);
            c.MseFit = NcsMse(data, fitted);
            if (c.MseFit < c.MseScan) c.Model = fitted;
        });
        var best = cands.OrderBy(c => double.IsNaN(c.MseFit) ? c.MseScan : Math.Min(c.MseScan, c.MseFit)).First();

        progress?.Invoke("Checking complexities with your under-layer...");
        // two layers: the film's level + 2, as a stack's is its layers' + 2 (the class stays the film's: the app matches
        // other samples' films by it)
        var p = new Fs8V2Path { Class = path.Class, Base = best, Level = path.Level + 2 };
        p.Trail.Add($"One {ClassName(path.Class)} {ThicknessText(source)} whose index changed by {GradingDeltaN(path):0.00} from top " +
                    $"to bottom (RMSE {path.MseFinal:0.00}), refitted as two layers on your under-layer.");
        p.Trail.Add(best.BottomNote);
        (p.Final, p.MseBase, p.MseFinal) = DecideComplexities(data, best.Model, result.Predicted[path.Class], floor,
            substrateKey, depol, lmIterations, p.Trail, p.Ladder, ct, "top", inherited);
        p.Score = p.MseFinal;
        if (TwoLayerViolation(p.Final) is { } why)
        {
            p.NotClass = why;
            p.Trail.Add($"Not two layers after the fit: {why}.");
        }
        return p;
    }

    /// <summary>Substrate detection decides on its own when one family's RMSE + 1 is at least this many times lower
    /// than the other's. TiN on Si sets it: fused silica fitted 3.1x better (0.36, a free-optics metal on Cauchy, vs the
    /// right single metal on Si at 3.25). In simulation no fixed margin or glass penalty worked alone: a glass penalty fixed
    /// 7 thin absorbers on Si and broke 6 thin metals on glass.</summary>
    public static double SubstrateClearRatio = 3.5;

    /// <summary>
    /// Substrate detection (one Run per substrate): Si vs the best transparent result (glass vs fused silica is just two
    /// network sets for the same kind of sample: the lower RMSE). Pick = the lower RMSE. Alternative = the other
    /// family's result when the data can't tell them apart, so the app asks the user (null = clear): the two are within
    /// <see cref="SubstrateClearRatio"/> on RMSE + 1 AND the better fit is not the simpler model (same class level or
    /// higher -- with the better fit also the simpler one, RMSE and Occam agree). Tested on 96 simulated films and the
    /// 31 FS-8 test samples on Si/glass: no wrong automatic choice; the user is asked on thin metals/conductors only (6 of
    /// 31 real: TiN, ScN, Ti), never on a dielectric. The lowest RMSE alone was wrong on 11 of 96 and on TiN/ScN.
    /// </summary>
    public static (Fs8V2Result Pick, Fs8V2Result Alternative) ChooseSubstrate(IReadOnlyList<Fs8V2Result> results)
    {
        var si = results.FirstOrDefault(r => r.Substrate == "si");
        // glass vs fused silica: the same escalation as the path pick (the simpler class stands unless the other's RMSE
        // + 1 is 35 % lower per level) -- on raw RMSE a Drude + UV-pole "TCO" at 0.55 on fused silica took Ta2O5 on
        // glass from its Cauchy at 1.00 on glass
        var clear = results.Where(r => r.Substrate != "si").OrderBy(r => r.Paths[0].Level).ThenBy(r => r.Paths[0].MseFinal).FirstOrDefault();
        foreach (var r in results.Where(r => r.Substrate != "si" && r != clear))
        {
            int climb = r.Paths[0].Level - clear.Paths[0].Level;
            if (climb > 0 && r.Paths[0].MseFinal + 1.0 <= Math.Pow(0.65, climb) * (clear.Paths[0].MseFinal + 1.0)
                || climb == 0 && r.Paths[0].MseFinal < clear.Paths[0].MseFinal) clear = r;
        }
        if (si == null || clear == null) return (si ?? clear, null);
        var (pick, other) = clear.Paths[0].MseFinal < si.Paths[0].MseFinal ? (clear, si) : (si, clear);
        bool close = other.Paths[0].MseFinal + 1.0 < SubstrateClearRatio * (pick.Paths[0].MseFinal + 1.0);
        bool simplerWins = pick.Paths[0].Level < other.Paths[0].Level;
        return (pick, close && !simplerWins ? other : null);
    }

    /// <summary>|Index grading| (%) on a picked single film at which a two-layer stack is tested with a one-level gate.
    /// Real graded single films go up to ~27 % (map-center Cauchy) -- they keep the pick unless a stack fits 35 % better.</summary>
    public static double LargeGradientPct = 10.0;

    /// <summary>Roughness (nm) above which a picked single film is tested for a second layer the same way (user rule).</summary>
    public static double LargeRoughnessNm = 8.0;

    /// <summary>A picked single film whose RMSE stays at or above this after its ladder fits badly: no single film
    /// explains the data, so the best two-layer stack is tested against it too (NbTiN 6.8 nm on 106 nm thermal SiO2
    /// came out as a 64 nm, n 2.31, k 0 Cauchy at 21.4 beside the metal-on-SiO2 stack at 8.2, which the four-level
    /// climb could not take). Judged with <see cref="PoorFitGate"/>, stricter than the grading/roughness signs. Si only.</summary>
    public static double PoorSingleFitFd = 10.0;

    /// <summary>With only the poor-fit sign, the stack replaces the single film if its raw RMSE is this much lower.</summary>
    public static double PoorFitGate = 0.50;

    /// <summary>When a large-gradient / thick-roughness sign is present, the stack replaces the single film if its raw
    /// RMSE is this much lower (no +1 floor).</summary>
    public static double SecondLayerGate = 0.25;

    /// <summary>A stack's roughness may be at most this fraction of its top layer's thickness (when it is added).</summary>
    public static double StackRoughnessFrac = 0.3;

    private enum Sio2Match { Different, Like, Same }

    /// <summary>Thermal SiO2 (library) vs the predicted under-layer at the measured wavelengths. Same: |n - n_SiO2| at
    /// most <see cref="Sio2SameDn"/> and k at most <see cref="Sio2SameK"/> at every one -- it IS the oxide, the library
    /// SiO2 replaces it. Like: within <see cref="Sio2LikeDn"/> / <see cref="Sio2LikeK"/> -- the network often models an
    /// oxide under-layer as a Tauc-Lorentz a little off (TiO2 on SiO2: n 1.51-1.70, k 0.07), so both are tried. The
    /// note says how they compared, for the trail.</summary>
    private static (IMaterialModel Sio2, Sio2Match Match, string Note) MatchThermalSio2(IMaterialModel predicted, double[] wls, string layersDir)
    {
        var (sio2, _) = TrainingRecipe.LoadLibraryFile(layersDir, ThermalSio2File);
        var (nP, kP, _) = predicted.CalculateOpticalConstants(wls);
        var (nS, _, _) = sio2.CalculateOpticalConstants(wls);
        double dn = nP.Zip(nS, (a, b) => Math.Abs(a - b)).Max(), kMax = kP.Max();
        var match = dn <= Sio2SameDn && kMax <= Sio2SameK ? Sio2Match.Same
            : dn <= Sio2LikeDn && kMax <= Sio2LikeK ? Sio2Match.Like : Sio2Match.Different;
        string note = $"Under-layer vs thermal SiO2: predicted n {nP.Min():0.000}-{nP.Max():0.000} (max |dn| {dn:0.000}), k up to {kMax:0.0000} -- " + match switch
        {
            Sio2Match.Same => "the same: the library thermal SiO2 is used (fixed).",
            Sio2Match.Like => "SiO2-like: tried both as the predicted optics and as the library thermal SiO2 (fixed).",
            _ => "different: the predicted optics are used (fixed).",
        };
        return (sio2, match, note);
    }

    private const string ThermalSio2File = @"Dielectrics\SiO2 (Thermal - Herzinger).txt";
    public static double Sio2SameDn = 0.04, Sio2SameK = 0.01, Sio2LikeDn = 0.20, Sio2LikeK = 0.10;

    /// <summary>2-D thickness scan of a stack candidate: 13 x 13 around the AI pair (±6 %, ±30 % under 30 nm),
    /// optical constants fixed -- the app path validated on the SiNx/SiO2 wafer (test_sinx_stack.py).</summary>
    private static void ScanStack(EllipsometryData data, Fs8V2Candidate c)
    {
        var (top, bot) = StackLayers(c.Model);
        static double[] Grid(double d0)
        {
            double span = d0 < 30 ? 0.30 : 0.06;
            return Enumerable.Range(0, 13).Select(i => Math.Max(0.5, d0 * (1 - span + 2 * span * i / 12.0))).ToArray();
        }
        double bestT = c.ThicknessAi, bestB = c.ThicknessAiBot, best = c.MseAi;
        foreach (double dt in Grid(c.ThicknessAi))
            foreach (double db in Grid(c.ThicknessAiBot))
            {
                top.Thickness.Value = dt;
                bot.Thickness.Value = db;
                double mse = NcsMse(data, c.Model);
                if (mse < best) { best = mse; bestT = dt; bestB = db; }
            }
        top.Thickness.Value = bestT;
        bot.Thickness.Value = bestB;
        c.ThicknessScan = bestT;
        c.ThicknessScanBot = bestB;
        c.MseScan = best;
    }

    /// <summary>"612.3 nm" for a film, "612.3 / 480.1 nm" (top / bottom) for a stack.</summary>
    public static string ThicknessText(ModelObject m)
    {
        var (top, bot) = StackLayers(m);
        bool stack = bot != null && bot.Thickness.Fit;   // a single film's under-layer is the fixed native oxide
        return stack ? $"{top.Thickness.Value:0.0} / {bot.Thickness.Value:0.0} nm" : $"{top.Thickness.Value:0.0} nm";
    }

    public static string Label(string k) => k switch
    {
        "nonUniformityPct" => "Non-uniformity",
        "roughnessNm" => "Roughness",
        "gradingPct" => "Index grading",
        "backsidePct" => "Backside reflection",
        "urbachTail" => "Urbach tail (kAmp)",
        "urbachExp" => "Urbach slope (Exp)",
        _ => k,
    };

    /// <summary>The ladder steps a path still has, as the app's path title reads them: ADDED and not REMOVED since.</summary>
    private static List<string> KeptSteps(IEnumerable<Fs8V2LadderStep> ladder)
    {
        var kept = new List<string>();
        foreach (var s in ladder)
            if (s.Decision?.StartsWith("ADDED", StringComparison.Ordinal) == true) kept.Add(s.Step);
            else if (s.Decision?.StartsWith("REMOVED", StringComparison.Ordinal) == true) kept.Remove(s.Step);
        return kept;
    }

    public static string Fmt(string k, double v) => k switch
    {
        "roughnessNm" => $"{v:0.00} nm",
        "urbachTail" => $"kAmp {v:0.#####}",
        "urbachExp" => $"Exp {v:0.00}",
        _ => $"{v:0.00} %",
    };

    /// <summary>Backside reflection when on: on or off, never fitted (user rule: there is rarely sensitivity to the %,
    /// and 100 % is the normal bare back surface).</summary>
    private const double BacksideOnPct = 100.0;

    /// <summary>Seed(s): the network's value when above the floor, else a default (grading: both signs; the Urbach tail
    /// a small kAmp; its slope the current Exp; backside always <see cref="BacksideOnPct"/>).</summary>
    private static double[] Seeds(string k, double pred, double floor, ModelObject cur) => k switch
    {
        "backsidePct" => new[] { BacksideOnPct },
        "urbachTail" => new[] { 1e-3 },
        "urbachExp" => new[] { FilmCauchy(cur)?.Params.Exp.Value ?? 1.5 },
        _ when Math.Abs(pred) >= floor => new[] { pred },
        "nonUniformityPct" => new[] { 3.0 },
        "roughnessNm" => new[] { 2.0 },
        "gradingPct" => new[] { 5.0, -5.0 },
        _ => new[] { floor * 4 },
    };

    private static void Add(ModelObject m, string k, double seed, string grade = "top")
    {
        switch (k)
        {
            case "nonUniformityPct":
                m.ThicknessNonUniformityEnabled = true;
                SetBounded(m.NonUniformityPercent, seed, 0, 15);
                break;
            case "roughnessNm":
                // a stack's top layer: roughness capped at StackRoughnessFrac of it -- on a thin top the two trade almost
                // 1:1 (HfO2 12.3 nm + 2.3 nm roughness on Al2O3 slid to 5 nm + 7.7 nm at the same RMSE). A stack top is
                // the film over a fitted-thickness layer (a single film's under-layer is the fixed native oxide)
                double roughMax = StackLayers(m) is ({ } topFilm, { Thickness.Fit: true })
                    ? Math.Clamp(StackRoughnessFrac * topFilm.Thickness.Value, 0.5, 25) : 25;
                LayerFactory.AddRoughness(m, Math.Min(seed, roughMax));
                SetBounded(m.Layers.First(l => l.Material is EMAModel { IsRoughness: true }).Thickness, Math.Min(seed, roughMax), 0, roughMax);
                break;
            case "gradingPct":
                var film = GradeFilm(m, grade);
                var graded = new GradedModel(film.Material);
                // wide: real films need it (the map-center Cauchy film: +26.9 % with 8.2 nm roughness)
                SetBounded(graded.Inhomogeneity, seed, -100, 100);
                film.Material = graded;
                break;
            case "backsidePct":
                m.IncludeBacksideReflection = true;
                m.BacksidePercent.Value = seed;
                m.BacksidePercent.Fit = false;
                break;
            case "urbachTail":   // kAmp only: Exp and Eg held (Eg is never fitted or varied)
                SetBounded(FilmCauchy(m).Params.kAmp, seed, 0, 10);
                break;
            case "urbachExp":    // only once kAmp is non-zero
                FilmCauchy(m).Params.Exp.Fit = true;
                break;
        }
    }

    /// <summary>A complexity parameter: seeded, fitted, within its physical range (a fit that ends on the edge is rejected).</summary>
    private static void SetBounded(Parameter p, double seed, double min, double max)
    {
        p.Min = min;
        p.Max = max;
        p.Value = Math.Clamp(seed, min, max);
        p.Fit = true;
    }

    /// <summary>
    /// The deepest local minima of the N,C,S MSE over thickness (log grid, 0.3 % steps, from <paramref name="lo"/> to
    /// <paramref name="hi"/> nm), everything else as in <paramref name="m"/>. Runs in parallel; m is not changed.
    /// </summary>
    private static List<double> GlobalMinima(EllipsometryData data, ModelObject m, double lo, double hi, int count)
    {
        var grid = new List<double>();
        for (double d = lo; d <= hi; d *= 1.003) grid.Add(d);
        var mse = new double[grid.Count];
        Parallel.For(0, grid.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) },
            () => m.DeepClone<ModelObject>(),
            (i, _, local) =>
            {
                Film(local).Thickness.Value = grid[i];
                mse[i] = NcsMse(data, local);
                return local;
            },
            _ => { });
        var minima = new List<(double D, double Mse)>();
        for (int i = 0; i < grid.Count; i++)
            if ((i == 0 || mse[i] <= mse[i - 1]) && (i == grid.Count - 1 || mse[i] <= mse[i + 1]) && double.IsFinite(mse[i]))
                minima.Add((grid[i], mse[i]));
        return minima.OrderBy(x => x.Mse).Take(count).Select(x => x.D).ToList();
    }

    private static void Remove(ModelObject m, string k, string grade = "top")
    {
        switch (k)
        {
            case "nonUniformityPct": m.ThicknessNonUniformityEnabled = false; m.NonUniformityPercent.Fit = false; break;
            case "roughnessNm": LayerFactory.RemoveRoughness(m); break;
            case "gradingPct": if (GradeFilm(m, grade) is { Material: GradedModel g } gf) gf.Material = g.Inner; break;
            case "backsidePct": m.IncludeBacksideReflection = false; m.BacksidePercent.Fit = false; break;
            case "urbachTail": FilmCauchy(m).Params.kAmp.Value = 0; FilmCauchy(m).Params.kAmp.Fit = false; FilmCauchy(m).Params.Exp.Fit = false; break;
            case "urbachExp": FilmCauchy(m).Params.Exp.Fit = false; break;
        }
    }

    private static double Value(ModelObject m, string k, string grade = "top") => k switch
    {
        "nonUniformityPct" => m.NonUniformityPercent.Value,
        "roughnessNm" => m.Layers.FirstOrDefault(l => l.Material is EMAModel { IsRoughness: true })?.Thickness.Value ?? 0,
        "gradingPct" => GradeFilm(m, grade)?.Material is GradedModel g ? g.Inhomogeneity.Value : 0,
        "backsidePct" => m.BacksidePercent.Value,
        "urbachTail" => FilmCauchy(m)?.Params.kAmp.Value ?? 0,
        "urbachExp" => FilmCauchy(m)?.Params.Exp.Value ?? 0,
        _ => 0,
    };

    private static Parameter ComplexityParam(ModelObject m, string k, string grade = "top") => k switch
    {
        "nonUniformityPct" => m.NonUniformityPercent,
        "roughnessNm" => m.Layers.FirstOrDefault(l => l.Material is EMAModel { IsRoughness: true })?.Thickness,
        "gradingPct" => (GradeFilm(m, grade)?.Material as GradedModel)?.Inhomogeneity,
        "urbachTail" => FilmCauchy(m)?.Params.kAmp,
        "urbachExp" => FilmCauchy(m)?.Params.Exp,
        _ => null,
    };

    private static bool AtBound(ModelObject m, string k, string grade = "top")
    {
        Parameter p = ComplexityParam(m, k, grade);
        if (p == null) return false;
        // kAmp lives on a log scale (real tails are 1e-4..1e-1 of a 0..10 range): an absolute tolerance there
        double tol = k == "urbachTail" ? 1e-6 : 1e-3 * Math.Max(1e-9, p.Max - p.Min);
        return p.Value <= p.Min + tol || p.Value >= p.Max - tol;
    }

    /// <summary>Fit flags for the app: the film's thickness and dispersion, non-uniformity when present; N,C,S fit.</summary>
    private static void PrepareForApp(ModelObject m, string cls)
    {
        m.LedCorrectionEnabled = true;
        m.IncludeDepolarization = false;   // fit N,C,S (the D channel only fed the network)
        var film = Film(m);
        film.Name = TrainingRecipe.KindOf(cls) switch
        {
            "cauchy" => "Cauchy film (AI v2)",
            "taucLorentz" => "Tauc-Lorentz film (AI v2)",
            "metal" => "Metal film (AI v2)",
            "tco" => "TCO film (AI v2)",
            _ => "Film (AI v2)",
        };
        // Fit EXACTLY what the network predicts for this class (its training parameters) plus thickness -- nothing the
        // data can't see: a Cauchy's C, kAmp, Exp, Eg (kAmp = 0 makes Exp and Eg have no effect at all) turned the LM
        // Jacobian singular, and then nothing moved, not even the thickness or an added roughness.
        foreach (var fp in Optimize.CollectAllParamsForModel(m).Values) fp.Ref.Fit = false;
        film.Thickness.Fit = true;
        FitClassParams(film, cls);
        if (m.ThicknessNonUniformityEnabled) m.NonUniformityPercent.Fit = true;
    }

    /// <summary>
    /// For the SDK, whose AI result holds only fitted values: <paramref name="pick"/>'s model finished by the LM. A
    /// two-layer stack's under-layer whose optics are still the network's estimate (a trained class, not a library
    /// file) is fitted with its training parameters free too (<see cref="FitUnderlayerOptics"/>), then fixed again at
    /// the fitted values -- one measurement can't pin down a buried layer's optics (user rule). Every model then gets a
    /// final LM fit to steady state of its free parameters (what a plain fit would still do) and the ladder's
    /// physicality checks. The network's own values are never returned: cancelled, or no finite fit, throws. Returns a
    /// new model and its RMSE; <paramref name="pick"/> is not changed.
    /// </summary>
    internal static (ModelObject Model, double Rmse) FinishForSdk(EllipsometryData data, Fs8V2Path pick, int lmIterations = 40,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var m = (pick?.Final ?? throw new InvalidOperationException("The AI fit found no model for this measurement."))
            .DeepClone<ModelObject>();
        // a trained stack: a film refitted on the user's under-layer (two layers, a film class) has the user's optics there
        if (pick.Base?.IsStack == true && TrainingRecipe.Load() is var recipe && !recipe.Classes.ContainsKey(pick.Class ?? ""))
        {
            if (!recipe.Stacks.TryGetValue(pick.Class ?? "", out var rs) || rs.Bottom == null || rs.Bottom.AsSubstrate
                || StackLayers(m).Bottom is not { } bottom)
                throw new InvalidOperationException("The AI fit's two-layer result could not be completed.");
            if (rs.Bottom.Class is { } cls && IsClassMaterial(bottom, cls))
                m = FitUnderlayerOptics(data, m, cls, recipe, lmIterations, ct);
        }

        var noTrail = new List<string>();
        var noLadder = new List<Fs8V2LadderStep>();
        FitSteady(data, m, Math.Max(lmIterations, 100), ct);
        double fitted = NcsMse(data, m);
        var (chk, rmse) = PinSubSpectrumEg(data, m, fitted, lmIterations, noTrail, noLadder, ct);
        (chk, rmse) = FixLosslessDrude(data, chk, rmse, lmIterations, noTrail, noLadder, ct);   // the longer fit can drive Br to ~0
        (chk, rmse) = PruneUnphysicalOscillators(data, chk, rmse, lmIterations, noTrail, noLadder, ct);
        (chk, rmse) = PinSubSpectrumEg(data, chk, rmse, lmIterations, noTrail, noLadder, ct);
        ct.ThrowIfCancellationRequested();   // the fits above stop early on a cancel: never return a part-finished model
        // the engine's ladder already applied these rules to its model: a term the final fit pushed past a limit is
        // pinned or removed only when the fit stays as good as the engine's own (never a clearly worse answer)
        if (!(rmse <= Math.Max(fitted, pick.MseFinal) * 1.05) && double.IsFinite(fitted)) (chk, rmse) = (m, fitted);
        if (!double.IsFinite(rmse)) throw new InvalidOperationException("The AI fit could not fit this measurement.");
        ResetBoundsToDefaults(chk);
        return (chk, rmse);
    }

    /// <summary>
    /// Every parameter's limits back to those of a fresh model of the same structure (each material, oscillator, layer
    /// and option as created new). A value outside a default limit keeps the engine's limit on that side (it holds the
    /// value, with the room the engine gave it: a bound right at the value would stop a refit there). Limits the engine set
    /// on the way -- a roughness cap from an intermediate thickness, a second Lorentz's search range, the IR pole's room
    /// from an intermediate Drude, an under-layer's trained ranges -- are not part of an SDK result. Values are not changed.
    /// </summary>
    private static void ResetBoundsToDefaults(ModelObject m)
    {
        ModelObject twin;
        try { twin = DefaultTwin(m); }
        catch { return; }   // a structure the twin can't copy keeps its limits (none of the engine-set kinds)
        var defaults = Optimize.CollectAllParamsForModel(twin);
        foreach (var (key, fp) in Optimize.CollectAllParamsForModel(m))
        {
            if (!defaults.TryGetValue(key, out var d)) continue;
            double v = fp.Ref.Value;
            fp.Ref.Min = !double.IsFinite(v) || v >= d.Ref.Min ? d.Ref.Min : Math.Min(fp.Ref.Min, v);
            fp.Ref.Max = !double.IsFinite(v) || v <= d.Ref.Max ? d.Ref.Max : Math.Max(fp.Ref.Max, v);
        }
    }

    /// <summary>A model with <paramref name="m"/>'s layers and materials, every parameter as newly created.</summary>
    private static ModelObject DefaultTwin(ModelObject m)
    {
        var t = new ModelObject();
        foreach (var layer in m.Layers)
        {
            if (layer.Material is EMAModel { IsRoughness: true })
            {
                LayerFactory.AddRoughness(t, 0);
                continue;
            }

            var mat = FreshMaterial(layer.Material);
            t.Layers.Add(layer.IsSubstrate ? LayerFactory.CreateSubstrate(mat, layer.Name) : LayerFactory.CreateFilm(mat, 0, layer.Name, 0));
        }

        LayerFactory.RecalculateLayerIndices(t);
        // the options switched on as in m: their parameters (non-uniformity, backside...) exist only while on
        t.ThicknessNonUniformityEnabled = m.ThicknessNonUniformityEnabled;
        t.IncludeBacksideReflection = m.IncludeBacksideReflection;
        t.AngleSpreadEnabled = m.AngleSpreadEnabled;
        t.DeltaOffsetEnabled = m.DeltaOffsetEnabled;
        return t;
    }

    private static IMaterialModel FreshMaterial(IMaterialModel mat) => mat switch
    {
        GradedModel g => new GradedModel(FreshMaterial(g.Inner)) { Type = g.Type },
        CauchyModel => new CauchyModel(new CauchyParameters()),
        CauchyFsModel => new CauchyFsModel(),
        OscillatorModel om => new OscillatorModel(new OscillatorParameters(new UniversalBackground(),
            om.Params.Oscillators.Select(o => (Model.Oscillators.OscillatorBase)Activator.CreateInstance(o.GetType())).ToList())),
        _ => mat.DeepClone<IMaterialModel>(),   // library tables, user EMA films: no limits the engine set
    };

    /// <summary>
    /// A stack's under-layer (class <paramref name="cls"/>) fitted with its training parameters free, inside the trained
    /// ranges (<see cref="BoundToTrainedRange"/>), best of 9 starts (each thickness x0.97 / 1 / 1.03, as the stack-order
    /// check: one start can stall), the unphysical-oscillator checks applied; then its optics fixed again (they are never
    /// fitted in the AI's model). Throws when no start fits finitely.
    /// </summary>
    private static ModelObject FitUnderlayerOptics(EllipsometryData data, ModelObject m, string cls, TrainingRecipe recipe,
        int lmIterations, CancellationToken ct)
    {
        var starts = new[] { 0.97, 1.0, 1.03 }.SelectMany(a => new[] { 0.97, 1.0, 1.03 }.Select(b => (a, b))).ToArray();
        var fits = new (ModelObject Model, double Mse)[starts.Length];
        Parallel.For(0, starts.Length, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var t = m.DeepClone<ModelObject>();
            var (top, bot) = StackLayers(t);
            FitClassParams(bot, cls);
            BoundToTrainedRange(bot, cls, recipe);
            top.Thickness.SetValueSilently(top.Thickness.Value * starts[i].a);
            bot.Thickness.SetValueSilently(bot.Thickness.Value * starts[i].b);
            FitSteady(data, t, lmIterations, ct);
            FitSteady(data, t, lmIterations, ct);
            fits[i] = (t, NcsMse(data, t));
        });
        ct.ThrowIfCancellationRequested();
        var ranked = fits.Where(f => f.Model != null && double.IsFinite(f.Mse)).OrderBy(f => f.Mse).ToList();
        if (ranked.Count == 0) throw new InvalidOperationException("The AI fit could not fit this measurement.");
        // a Tauc-Lorentz under-layer stays inside the trained domain (Br < 1.95 En, En > Eg, as the training's sanitizer):
        // the best start that does; if none, the best one with Br and En held at the domain's edge, refitted
        // (a Tauc-Lorentz outside it is still a valid continuation that passes Kramers-Kronig): preferred when it costs
        // at most 5 % of RMSE, never forced at a larger cost
        var best = ranked[0];
        var inDomain = ranked.FirstOrDefault(f => InTlDomain(StackLayers(f.Model).Bottom));
        if (inDomain.Model != null && inDomain.Mse <= TlDomainCost * best.Mse) best = inDomain;
        else best = PreferTlDomain(data, best, lmIterations, ct);
        // the physicality checks for the under-layer only: the top layer (judged by the engine's ladder) is held fixed
        // meanwhile, so none of its terms is pinned or removed here
        int ti = best.Model.Layers.IndexOf(StackLayers(best.Model).Top);
        var topFlags = Optimize.CollectAllParamsForModel(best.Model).Where(kv => kv.Value.LayerIndex == ti)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Ref.Fit);
        foreach (var (key, _) in topFlags) Optimize.CollectAllParamsForModel(best.Model)[key].Ref.Fit = false;
        var noTrail = new List<string>();
        var noLadder = new List<Fs8V2LadderStep>();
        var (cur, mse) = PinSubSpectrumEg(data, best.Model, best.Mse, lmIterations, noTrail, noLadder, ct);
        (cur, mse) = PruneUnphysicalOscillators(data, cur, mse, lmIterations, noTrail, noLadder, ct);
        (cur, mse) = PinSubSpectrumEg(data, cur, mse, lmIterations, noTrail, noLadder, ct);
        ct.ThrowIfCancellationRequested();
        // a refit above (an Eg pinned below the spectrum) can carry the free Br and En out of the domain again
        (cur, _) = PreferTlDomain(data, (cur, mse), lmIterations, ct);
        foreach (var (key, fp) in Optimize.CollectAllParamsForModel(cur))
            if (topFlags.TryGetValue(key, out bool f)) fp.Ref.Fit = f;
        SetClassParamsFit(StackLayers(cur).Bottom, cls, false);

        // the trained-range bounds served the fit only: the returned layer keeps the material's own limits (the
        // training ranges are not part of any result)
        var original = Optimize.CollectAllParamsForModel(m);
        int bi = cur.Layers.IndexOf(StackLayers(cur).Bottom);
        foreach (var (key, fp) in Optimize.CollectAllParamsForModel(cur))
            if (fp.LayerIndex == bi && original.TryGetValue(key, out var o))
            {
                fp.Ref.Min = Math.Min(o.Ref.Min, fp.Ref.Value);
                fp.Ref.Max = Math.Max(o.Ref.Max, fp.Ref.Value);
            }
        return cur;
    }

    /// <summary>The trained Tauc-Lorentz domain's broadening limit: Br below this many times En.</summary>
    private const double TlBrPerEn = 1.95;

    /// <summary>At most this RMSE ratio is paid to keep a buried Tauc-Lorentz inside the trained domain.</summary>
    private const double TlDomainCost = 1.05;

    /// <summary><paramref name="fit"/> itself when its under-layer is inside the trained Tauc-Lorentz domain; else a copy
    /// brought inside (<see cref="HoldInTlDomain"/>) when that costs at most <see cref="TlDomainCost"/>, else
    /// <paramref name="fit"/>.</summary>
    private static (ModelObject Model, double Mse) PreferTlDomain(EllipsometryData data, (ModelObject Model, double Mse) fit,
        int lmIterations, CancellationToken ct)
    {
        if (InTlDomain(StackLayers(fit.Model).Bottom)) return fit;
        var held = HoldInTlDomain(data, fit.Model.DeepClone<ModelObject>(), lmIterations, ct);
        return held.Mse <= TlDomainCost * fit.Mse ? held : fit;
    }

    /// <summary>The stack's under-layer brought into the trained Tauc-Lorentz domain: an En not above Eg is held at Eg +
    /// 0.1 eV (and Eg where it is) and a Br not below 1.95 En at 0.95 of that limit, all fixed, and the model is refitted.
    /// Changes <paramref name="t"/>; throws when the refit is not finite.</summary>
    private static (ModelObject Model, double Mse) HoldInTlDomain(EllipsometryData data, ModelObject t, int lmIterations,
        CancellationToken ct)
    {
        var bottom = StackLayers(t).Bottom;
        var mat = bottom?.Material is GradedModel gb ? gb.Inner : bottom?.Material;
        foreach (var tl in (mat as OscillatorModel)?.Params.Oscillators.OfType<Model.Oscillators.TaucLorentzOscillator>()
                            ?? Enumerable.Empty<Model.Oscillators.TaucLorentzOscillator>())
        {
            if (!tl.Enabled) continue;
            if (!(tl.En.Value > tl.Eg.Value)) { tl.En.SetValueSilently(tl.Eg.Value + 0.1); tl.En.Fit = false; tl.Eg.Fit = false; }
            if (!(tl.Br.Value < TlBrPerEn * tl.En.Value)) { tl.Br.SetValueSilently(0.95 * TlBrPerEn * tl.En.Value); tl.Br.Fit = false; tl.En.Fit = false; }
        }

        FitSteady(data, t, lmIterations, ct);
        ct.ThrowIfCancellationRequested();
        double mse = NcsMse(data, t);
        if (!double.IsFinite(mse)) throw new InvalidOperationException("The AI fit could not fit this measurement.");
        return (t, mse);
    }

    /// <summary>Every enabled Tauc-Lorentz term of the layer inside the trained domain (Br &lt; 1.95 En, En &gt; Eg);
    /// true for any other material.</summary>
    private static bool InTlDomain(LayerModel layer)
    {
        var mat = layer?.Material is GradedModel g ? g.Inner : layer?.Material;
        return mat is not OscillatorModel om || om.Params.Oscillators.OfType<Model.Oscillators.TaucLorentzOscillator>()
            .Where(t => t.Enabled).All(t => t.Br.Value < TlBrPerEn * t.En.Value && t.En.Value > t.Eg.Value);
    }

    /// <summary>Is <paramref name="layer"/>'s material the dispersion model class <paramref name="cls"/> is trained as
    /// (a library file put in its place -- thermal SiO2 -- is not)?</summary>
    private static bool IsClassMaterial(LayerModel layer, string cls)
    {
        var mat = layer.Material is GradedModel g ? g.Inner : layer.Material;
        string kind = TrainingRecipe.KindOf(cls);
        if (kind == "cauchy") return mat is CauchyModel;
        bool oscillatorClass = kind is "taucLorentz" or "metal" or "tco" || kind.StartsWith("multiOsc", StringComparison.Ordinal);
        return oscillatorClass && mat is OscillatorModel;
    }

    /// <summary>
    /// A layer's training parameters (<see cref="FitClassParams"/>) bounded to class <paramref name="cls"/>'s trained
    /// range, widened by 10 % of it on each side (log-spaced ranges in log), never past the parameter's own limits;
    /// Cauchy B ≥ 0 (normal dispersion); a Tauc-Lorentz En within the trained Eg + dEn. The limits are widened to hold
    /// each starting value, which never moves.
    /// </summary>
    private static void BoundToTrainedRange(LayerModel layer, string cls, TrainingRecipe recipe)
    {
        if (!recipe.Classes.TryGetValue(cls, out var rc)) return;
        (double Lo, double Hi)? Range(string name)
        {
            if (rc.Params == null || !rc.Params.TryGetValue(name, out var r)) return null;
            double lo = Math.Min(r.Lo, r.Hi), hi = Math.Max(r.Lo, r.Hi);
            if (r.Dist == "log" && lo > 0)
            {
                double f = Math.Pow(hi / lo, 0.1);
                return (lo / f, hi * f);
            }
            double w = 0.1 * (hi - lo);
            return (lo - w, hi + w);
        }
        void Bound(Parameter p, (double Lo, double Hi)? range, double floor = double.NegativeInfinity)
        {
            if (p == null || range is not { } b) return;
            double lo = Math.Max(p.Min, Math.Max(b.Lo, floor)), hi = Math.Min(p.Max, b.Hi);
            if (!(lo <= hi)) return;   // no overlap with the parameter's own limits: leave them
            // the limits always hold the starting value (the engine's answer, possibly refined past the trained range in
            // its detection fit): the fit starts from it unchanged and can only improve on it
            if (double.IsFinite(p.Value)) { lo = Math.Min(lo, p.Value); hi = Math.Max(hi, p.Value); }
            p.Min = lo;
            p.Max = hi;
        }

        switch (layer.Material is GradedModel g ? g.Inner : layer.Material)
        {
            case CauchyModel c:
                Bound(c.Params.A, Range("A"));
                Bound(c.Params.B, Range("B"), floor: 0);
                break;
            case OscillatorModel o when (rc.Model ?? cls) == "taucLorentz":
                Bound(o.Params.Background.Einf, Range("Einf"));
                foreach (var tl in o.Params.Oscillators.OfType<Model.Oscillators.TaucLorentzOscillator>())
                {
                    Bound(tl.Amp, Range("Amp"));
                    Bound(tl.Br, Range("Br"));
                    Bound(tl.Eg, Range("Eg"));
                    if (Range("Eg") is { } eg && Range("dEn") is { } den) Bound(tl.En, (eg.Lo + den.Lo, eg.Hi + den.Hi));
                }
                break;
        }
    }

    /// <summary>Fit flags for one layer of class <paramref name="cls"/>: exactly its training parameters.</summary>
    private static void FitClassParams(LayerModel film, string cls) => SetClassParamsFit(film, cls, true);

    /// <summary>Sets the fit flag of a layer's training parameters (class <paramref name="cls"/>), nothing else.</summary>
    private static void SetClassParamsFit(LayerModel film, string cls, bool fit)
    {
        var mat = film.Material is GradedModel g ? g.Inner : film.Material;
        switch (mat)
        {
            case CauchyModel c:
                c.Params.A.Fit = fit;
                c.Params.B.Fit = fit;
                break;
            case OscillatorModel o:
                o.Params.Background.Einf.Fit = fit;
                // ε∞ never below 1 in the AI's fits (user, 2026-12-10). The networks answer inside their trained ranges
                // (a Tauc-Lorentz film: 0.8 to 2.5), but the fits after them had ε∞ free down to the parameter's own
                // 0.001, and on an a-Si film it ended there, trading against the oscillator. Not the SiGe class: it
                // is trained from 0.3 and was calibrated that way.
                if (fit && cls.IndexOf("siGe", StringComparison.OrdinalIgnoreCase) < 0 && o.Params.Background.Einf is { } einf && einf.Min < 1)
                {
                    einf.Min = 1;
                    if (einf.Value < 1) einf.Value = 1;
                }
                if (cls.StartsWith("multiOsc", StringComparison.Ordinal))
                    o.Params.Background.UVAmp.Fit = o.Params.Background.UVEn.Fit = fit;
                foreach (var osc in o.Params.Oscillators)
                    foreach (var p in osc.Parameters) p.Fit = fit;
                break;
        }
    }

    /// <summary>
    /// A parameter is "determined" when |value| is at least this many times its 90 % error bar (user rule: an error bar
    /// about equal to the value means the data can't tell the term from off; 10x = well determined). The error bar comes
    /// from the full covariance, so correlation is already in it -- pairwise rho alone is no gate (film d and A sit at
    /// rho -0.99 and are both needed).
    /// </summary>
    public static double DeterminedRatio = 2.0;

    /// <summary>
    /// |value| / 90 % error bar of every fitted parameter at the CURRENT values (a 0-iteration fit: the Jacobian only, on
    /// N, C, S). A parameter without an error bar (zero column, dropped by the pseudo-inverse) gets 0: the data can't see
    /// it. Not fitted: +inf (nothing to judge).
    /// </summary>
    private static Func<Parameter, double> ErrorRatios(EllipsometryData data, ModelObject m)
    {
        bool d = m.IncludeDepolarization, mm = m.MuellerModeling;
        m.IncludeDepolarization = false;
        m.MuellerModeling = false;   // N, C, S, also on a Mueller matrix measurement
        IReadOnlyDictionary<string, double> errs;
        try
        {
            var opt = new Optimize(data, m, maxIter: 0);
            opt.RunFit(gridSearchStart: false);
            errs = opt.LastFitErrors;
        }
        catch { return _ => double.PositiveInfinity; }
        finally { m.IncludeDepolarization = d; m.MuellerModeling = mm; }
        if (errs.Count == 0) return _ => double.PositiveInfinity;   // no error bars at all: no judgement
        var ratio = new Dictionary<Parameter, double>(ReferenceEqualityComparer.Instance);
        foreach (var (name, fp) in Optimize.CollectAllParamsForModel(m))
            if (fp.Ref.Fit)
                ratio[fp.Ref] = errs.TryGetValue(name, out var e) && e > 0 ? Math.Abs(fp.Ref.Value) / e : 0;
        return p => p != null && ratio.TryGetValue(p, out var r) ? r : double.PositiveInfinity;
    }

    /// <summary>Is the complexity's value determined (its error-bar ratio at least <see cref="DeterminedRatio"/>)? The
    /// Urbach slope and the (unfitted) backside % have no "off" value to test against: always yes.</summary>
    private static bool Determined(Func<Parameter, double> ratios, ModelObject m, string k, string grade) =>
        k is "urbachExp" or "backsidePct" || ComplexityParam(m, k, grade) is not { } p || ratios(p) >= DeterminedRatio;

    private static string RatioText(Func<Parameter, double> ratios, ModelObject m, IEnumerable<string> keys, string grade) =>
        " [" + string.Join(", ", keys.Select(k => ComplexityParam(m, k, grade) is { } p && k is not ("urbachExp" or "backsidePct")
            ? $"{Label(k)} {ratios(p):0.0}x its error bar" : null).Where(s => s != null)) + "]";

    /// <summary>The app's RMSE on N, C, S only (sqrt(mean sq) x 1000).</summary>
    public static double NcsMse(EllipsometryData data, ModelObject m)
    {
        bool d = m.IncludeDepolarization, mm = m.MuellerModeling;
        m.IncludeDepolarization = false;
        m.MuellerModeling = false;
        try
        {
            var opt = new Optimize(data, m, maxIter: 1, forwardOnly: true);
            return opt.ComputeMSE(opt.ComputeModel());
        }
        finally { m.IncludeDepolarization = d; m.MuellerModeling = mm; }
    }

    /// <summary>Best thickness on a grid around the candidate (±15 %, ±50 % for thin films), everything else fixed.</summary>
    private static void ScanThickness(EllipsometryData data, Fs8V2Candidate c)
    {
        var film = Film(c.Model);
        double d0 = c.ThicknessAi;
        double span = d0 < 30 ? 0.5 : 0.15;
        double lo = Math.Max(0.5, d0 * (1 - span)), hi = d0 * (1 + span);
        double step = Math.Max(0.1, d0 * 0.002);
        double bestD = d0, best = c.MseAi;
        for (double d = lo; d <= hi; d += step)
        {
            film.Thickness.Value = d;
            double mse = NcsMse(data, c.Model);
            if (mse < best) { best = mse; bestD = d; }
        }
        film.Thickness.Value = bestD;
        c.ThicknessScan = bestD;
        c.MseScan = best;
    }

    /// <summary>"Tauc-Lorentz, 718.3 nm, MSE 7.5 (from AI 186 -> scan 9.1 -> LM 7.5)".</summary>
    public static string Describe(Fs8V2Candidate c)
    {
        string name = ClassName(c.Class);
        double fin = double.IsNaN(c.MseFit) ? c.MseScan : Math.Min(c.MseScan, c.MseFit);
        return $"{name}, {ThicknessText(c.Model)}, N,C,S MSE {fin:0.0} " +
               $"(AI {c.MseAi:0.0} -> thickness scan {c.MseScan:0.0}{(double.IsNaN(c.MseFit) ? "" : $" -> LM {c.MseFit:0.0}")})";
    }

    public static string ClassName(string cls) => cls switch
    {
        "cauchy" => "Cauchy", "taucLorentz" => "Tauc-Lorentz", "metal" => "Metal", "tco" => "TCO", "siGe" => "SiGe (Tauc-Lorentz)",
        "multiOsc1" => "Multi-osc (1 Gaussian)", "multiOsc2" => "Multi-osc (2 Gaussians)",
        "cauchyOnTL" => "Cauchy on Tauc-Lorentz", "tlOnCauchy" => "Tauc-Lorentz on Cauchy", "cauchyOnCauchy" => "Cauchy on Cauchy",
        "metalOnCauchy" => "Metal on Cauchy", "metalOnSiO2" => "Metal on thermal SiO2",
        "cauchyOnMetal" => "Cauchy on a metal substrate", "tlOnMetal" => "Tauc-Lorentz on a metal substrate",
        "cauchyOnTLOnMetal" => "Cauchy on Tauc-Lorentz on a metal substrate",
        "tlOnCauchyOnMetal" => "Tauc-Lorentz on Cauchy on a metal substrate",
        "cauchyOnCauchyOnMetal" => "Cauchy on Cauchy on a metal substrate",
        "oxideOnMetal" => "Oxide on a metal film", _ => cls,
    };

    /// <summary>The complexity keys the experts predict (the rest of a class's predictions are its optical constants).</summary>
    public static bool IsComplexity(string k) => k is "roughnessNm" or "gradingPct" or "nonUniformityPct" or "backsidePct";
}
