using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;

namespace FilmSense.Sdk;

/// <summary>
/// The AI fit's answer: the fitted model and what describes it. Every value the AI estimated was refined by
/// Levenberg-Marquardt (a buried layer's optics first, then held fixed in the final fit).
/// </summary>
/// <param name="Substrate">The substrate model used ("si", "glass", "sio2").</param>
/// <param name="Structure">The layer structure in words (e.g. "Cauchy", "Metal on thermal SiO2").</param>
/// <param name="Thickness">Film thickness(es), in words.</param>
/// <param name="Rmse">The RMSE of the fitted model.</param>
/// <param name="Model">The fitted model.</param>
public sealed record AiFitResult(string Substrate, string Structure, string Thickness, double Rmse, FilmModel Model)
{
    /// <summary>
    /// With automatic substrate detection: another substrate the data cannot rule out (a thin absorbing film can fit on
    /// Si and on glass), or null. Ask the user which substrate the sample is; if they choose this one, run
    /// <see cref="AiFitting.Run"/> again with it.
    /// </summary>
    public string? OtherPossibleSubstrate { get; init; }

    /// <summary>A warning about this result: the data looks like a film on a metal (or other absorbing) substrate, which
    /// the AI's substrates can't represent — model the substrate yourself (<see cref="FilmModel.SetSubstrate"/>) and fit.
    /// Only checked with automatic substrate detection.</summary>
    public bool MetalSubstrateSuspected { get; init; }

    /// <summary>A warning about this result: the AI picked one film whose index changes by 0.5 or more from its top to
    /// its bottom (<see cref="IndexChangeTopToBottom"/>), which most likely means a second film under it. Ask the user
    /// whether there is an under-layer; if there is, add it under the film with its optical constants fixed, remove the
    /// film's gradient, and fit.</summary>
    public bool UnderlayerSuspected { get; init; }

    /// <summary>The top film's index change from its top to its bottom, |n(top) − n(bottom)| at 633 nm, when the AI picked
    /// one graded film; 0 otherwise.</summary>
    public double IndexChangeTopToBottom { get; init; }
}

/// <summary>The AI fit: finds the layer structure for a measurement and returns it fitted (Levenberg-Marquardt).</summary>
public static class AiFitting
{
    /// <summary>Pass as the substrate to detect it (Si, glass, fused silica), as FS Studio's AI button does.</summary>
    public const string AutoSubstrate = "auto";

    /// <summary>Substrates with installed AI models.</summary>
    public static IReadOnlyList<string> AvailableSubstrates
    {
        get
        {
            Guard.Enter();
            return Fs8V2InferenceService.Substrates.Where(Fs8V2InferenceService.IsAvailable).ToList();
        }
    }

    /// <summary>
    /// Runs the AI fit on <paramref name="measurement"/> and returns the fitted model. <paramref name="substrate"/> is
    /// "si", "glass" or "sio2" (any letter case), or <see cref="AutoSubstrate"/> (the default) to detect it. Takes a few
    /// seconds; run it off the UI thread. Cancelling throws <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <param name="verbose">Receives short progress lines and, at the end, the final result (substrate, structure,
    /// thickness, RMSE). For example <c>Console.WriteLine</c>. Called on the thread that called Run, one line at a time.</param>
    public static AiFitResult Run(Measurement measurement, string substrate = AutoSubstrate, Action<string>? verbose = null,
        CancellationToken cancellation = default)
    {
        Guard.Enter("ai");
        ArgumentNullException.ThrowIfNull(measurement);
        AssetProtection.Enable();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var gate = new object();
        void Say(string line) { if (verbose != null) lock (gate) verbose(line); }

        // nothing the engine reports on the way is forwarded (progress: null), and a cancel that ends a run early
        // throws at every stage below: only finished results come out
        AiFitResult result;
        string requested = (substrate ?? "").Trim();
        if (!string.Equals(requested, AutoSubstrate, StringComparison.OrdinalIgnoreCase))
        {
            string? sub = Fs8V2InferenceService.Substrates.FirstOrDefault(s => string.Equals(s, requested, StringComparison.OrdinalIgnoreCase));
            if (sub == null || !Fs8V2InferenceService.IsAvailable(sub))
                throw new InvalidOperationException($"No AI model is installed for the substrate \"{substrate}\".");
            Say($"AI fit on {sub}…");
            var r = Fs8V2InferenceService.Run(measurement.Data, sub, progress: null, ct: cancellation);
            cancellation.ThrowIfCancellationRequested();
            result = Result(r, Finish(measurement, r, cancellation));
        }
        else
        {
            var subs = AvailableSubstrates;
            if (subs.Count == 0) throw new InvalidOperationException("No AI models are installed.");
            Say("AI fit: detecting the substrate…");
            List<Fs8V2Result> results;
            try
            {
                results = subs.AsParallel().WithCancellation(cancellation)
                    .Select(s => Fs8V2InferenceService.Run(measurement.Data, s, progress: null, ct: cancellation))
                    .ToList();
            }
            catch (AggregateException ae) when (ae.InnerExceptions.Count > 0)
            {
                // the substrates fail for the same reason (the data): one exception, as with a named substrate
                var first = ae.InnerExceptions.FirstOrDefault(e => e is OperationCanceledException) ?? ae.InnerExceptions[0];
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }
            cancellation.ThrowIfCancellationRequested();
            results = results.Where(r => r.Paths.Count > 0 && r.Final != null).ToList();
            if (results.Count == 0) throw new InvalidOperationException("The AI fit found no model for this measurement.");

            // the substrate decided as FS Studio decides it (its thresholds are tuned on the engine's RMSEs: deciding on
            // the finished ones changed 2 of 48 test samples, one for the worse); only the picked answer is finished
            bool metal = Fs8V2InferenceService.MetalSubstrateSuspect(results) is { MetalSubstrateCandidates.Count: > 0 };
            var (pick, other) = Fs8V2InferenceService.ChooseSubstrate(results);
            result = Result(pick, Finish(measurement, pick, cancellation))
                with { OtherPossibleSubstrate = other?.Substrate, MetalSubstrateSuspected = metal };
            if (metal) Say("Warning: the data looks like a film on a metal substrate; model the substrate yourself.");
            if (other != null) Say($"The substrate could also be {other.Substrate}: confirm it (to fit on {other.Substrate}, run again with \"{other.Substrate}\").");
        }

        if (result.UnderlayerSuspected)
            Say($"Warning: the film's index changes by {result.IndexChangeTopToBottom:0.00} from top to bottom; there is most likely an under-layer.");
        Say($"Done: {result.Structure}, {result.Thickness} on {result.Substrate}, RMSE {result.Rmse:0.000}, {sw.Elapsed.TotalSeconds:0.0} s.");
        return result;
    }

    // The picked answer finished by the fit (a buried layer's optics fitted, a final fit to steady state); throws when
    // cancelled or when it can't be fitted.
    private static (ModelObject Model, double Rmse) Finish(Measurement measurement, Fs8V2Result r, CancellationToken ct) =>
        r.Paths.Count > 0 ? Fs8V2InferenceService.FinishForSdk(measurement.Data, r.Paths[0], ct: ct)
            : throw new InvalidOperationException("The AI fit found no model for this measurement.");

    // The result from the finished model only; layer names without the engine's tags.
    private static AiFitResult Result(Fs8V2Result r, (ModelObject Model, double Rmse) fit)
    {
        var model = fit.Model;
        foreach (var layer in model.Layers)
            layer.Name = (layer.Name ?? "").Replace(", AI v2)", ")").Replace(" (AI v2)", "").Replace(", flipped)", ")");
        // the finished film's grading (a stack has its under-layer already)
        double dn = r.Paths[0].Base?.IsStack == true ? 0 : Fs8V2InferenceService.GradingDeltaN(model);
        return new AiFitResult(
            r.Substrate ?? "",
            Structure(r.Paths[0], model),
            Fs8V2InferenceService.ThicknessText(model),
            fit.Rmse,
            new FilmModel(model))
        {
            IndexChangeTopToBottom = dn,
            UnderlayerSuspected = dn >= Fs8V2InferenceService.SecondLayerDeltaN,
        };
    }

    // The structure in words, matching the returned model: a stack whose under-layer is a library material (the engine
    // puts the library thermal SiO2 in place of a predicted one that matches it) is named after that material.
    private static string Structure(Fs8V2Path pick, ModelObject model)
    {
        string name = StructureName(pick.Class);
        if (pick.Base?.IsStack != true)
        {
            // a single film whose layer is no longer its class's model (it collapsed onto the library native oxide) is
            // named after the layer it is
            string kind = FilmSenseStudio.Analysis.TrainingRecipe.KindOf(pick.Class);   // siGe: a Tauc-Lorentz film
            if (kind is not ("cauchy" or "taucLorentz" or "metal" or "tco") && !kind.StartsWith("multiOsc", StringComparison.Ordinal))
                return name;
            var film = model.Layers.LastOrDefault(l => !l.IsSubstrate && l.Material is not FilmSenseStudio.Model.EMAModel { IsRoughness: true });
            if (film == null) return "Bare substrate";
            var fm = film.Material is FilmSenseStudio.Model.GradedModel gf ? gf.Inner : film.Material;
            bool same = kind == "cauchy" ? fm is FilmSenseStudio.Model.CauchyModel : fm is FilmSenseStudio.Model.OscillatorModel;
            return same || string.IsNullOrWhiteSpace(film.Name) ? name : film.Name.Trim();
        }
        var (_, bottom) = Fs8V2InferenceService.StackLayers(model);
        var mat = bottom?.Material is FilmSenseStudio.Model.GradedModel g ? g.Inner : bottom?.Material;
        if (bottom == null || mat is FilmSenseStudio.Model.CauchyModel or FilmSenseStudio.Model.OscillatorModel) return name;
        int on = name.IndexOf(" on ", StringComparison.Ordinal);
        if (on < 0) return name;
        string label = (bottom.Name ?? "").Contains("SiO2", StringComparison.OrdinalIgnoreCase) ? "thermal SiO2"
            : System.Text.RegularExpressions.Regex.Replace(bottom.Name ?? "", @"\s*\(bottom[^)]*\)\s*$", "").Trim();
        return label.Length > 0 ? name[..on] + " on " + label : name;
    }

    // A structure in words; an unknown key is never passed through as it is.
    private static string StructureName(string cls)
    {
        string name = Fs8V2InferenceService.ClassName(cls);
        return name != cls ? name : cls != null && cls.Contains("On", StringComparison.Ordinal) ? "Two-layer stack" : "Film";
    }
}
