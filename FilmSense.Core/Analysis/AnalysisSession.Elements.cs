#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Elements;
using Newtonsoft.Json;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Mueller element models in the Analysis window: when the model is a retarder or a polarizer (<see cref="ModelObject.Element"/>)
/// it is fitted to the current Mueller matrix measurement (<see cref="CurrentMueller"/>) by the toolbar's Fit and drawn by
/// Generate, like a layer model; the layer stack is unused. Its matrix is what the Mueller views compare the measurement with
/// (<see cref="MuellerModelKind.Element"/>), and its terms are plotted against wavelength (the Graphs panel's element plot):
/// as an LED centred at each wavelength would read them (<see cref="ElementConvolved"/>), with each LED's own values from the
/// measured matrix (<see cref="ElementLedValues"/>).
/// </summary>
public sealed partial class AnalysisSession
{
    /// <summary>The model is a Mueller element model (not in System Model mode).</summary>
    public bool IsElementMode => !IsSystemMode && Model?.Element != null;

    /// <summary>The element model, or null.</summary>
    public ElementModel? Element => IsElementMode ? Model.Element : null;

    /// <summary>rms of measured − model (raw) for the current element model and measurement; NaN without one.</summary>
    public double ElementRmse { get; private set; } = double.NaN;

    /// <summary>Per LED rms (raw) from the last generate.</summary>
    public double[] ElementLedRms { get; private set; } = Array.Empty<double>();

    /// <summary>Each term's value at every LED from the measured matrix (each LED fitted on its own), for the plots; null
    /// until a generate with a measurement, or when it couldn't be made.</summary>
    public ElementLedValues? ElementLedValues { get; private set; }

    /// <summary>Raised when the element model was generated or fitted (its curves, rms and per-LED values changed).</summary>
    public event EventHandler? ElementChanged;

    /// <summary>The last element fit's grid searches (rms at each Peaks, …): the aliases a fringe fit chose between; none once
    /// the model is another one (an undo, another model opened).</summary>
    public IReadOnlyList<ElementSearch> ElementSearches =>
        Element is { } el && ReferenceEquals(el, _elementSearchesFor) ? _elementSearches : Array.Empty<ElementSearch>();

    private IReadOnlyList<ElementSearch> _elementSearches = Array.Empty<ElementSearch>();
    private ElementModel? _elementSearchesFor;   // the model the searches were made for

    private int _elementLedSeq;
    private string? _elementLedKey;
    private CancellationTokenSource? _elementLedCts;   // the latest background per-LED request's (a newer one cancels it)

    /// <summary>A new element model for the current measurement (its LEDs, starting values from FS Studio's quick fits),
    /// installed as the model in one undo step.</summary>
    public void NewElementModel(ElementKind kind)
    {
        var leds = ElementLeds();
        var element = kind == ElementKind.Retarder ? ElementModel.CreateRetarder(leds) : ElementModel.CreatePolarizer(leds);
        if (CurrentMueller is { } data) ElementFitter.Seed(element, data);
        ApplyModel(new ModelObject { Element = element }, $"Before {element.Name} model");
        _elementLedKey = null;
    }

    /// <summary>The LEDs an element model takes: the Mueller measurement's, else the measured data's, else the FS-8's.</summary>
    private double[] ElementLeds()
    {
        if (CurrentMueller is { Wavelengths.Length: > 0 } m) return m.Wavelengths.ToArray();
        if (MeasuredData is { } d && d.Wavelengths.Length > 0) return d.Wavelengths.ToArray();
        return FsLedDefaults.Fs8Table.Select(s => s.P).ToArray();
    }

    /// <summary>The element model's rms against the measurement, its Mueller views and (in the background) its per-LED values.</summary>
    private void GenerateElement()
    {
        var el = Element;
        if (el == null) return;
        var data = CurrentMueller;
        bool ledsChanged = false;
        if (data != null)
        {
            var ledsBefore = el.LedWavelengths;
            el.SetLeds(data.Wavelengths);
            ledsChanged = !ledsBefore.SequenceEqual(el.LedWavelengths);
            try
            {
                ElementRmse = ElementFitter.Rms(el, data, out var per);
                ElementLedRms = per;
            }
            catch (Exception ex)
            {
                Services.AppLog.Warn($"Element model: the rms couldn't be computed: {ex.Message}");
                ElementRmse = double.NaN;
                ElementLedRms = Array.Empty<double>();
            }
            RefreshElementLedValues(el, data);
        }
        else
        {
            // A request still running was for the measurement gone: it stops, and nothing it made is shown.
            _elementLedCts?.Cancel();
            _elementLedCts = null;
            ++_elementLedSeq;
            ElementRmse = double.NaN;
            ElementLedRms = Array.Empty<double>();
            ElementLedValues = null;
            ElementConvolved = null;
        }
        if (ledsChanged) ModelChanged?.Invoke(this, EventArgs.Empty);   // other LEDs: new per-LED parameters, the editor rebuilds
        GeneratedChanged?.Invoke(this, EventArgs.Empty);
        MuellerModelChanged?.Invoke(this, EventArgs.Empty);
        ElementChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The per-LED values for the plots, recomputed in the background when the measurement, the kind, the concept,
    /// which terms fit or what the held terms hold fixed changed (they start from the model's values, so a fit refreshes
    /// them too). A newer request stops the one before.</summary>
    private void RefreshElementLedValues(ElementModel el, MuellerData data, bool force = false)
    {
        // The measured per-LED values: again only when the measurement, the kind, the concept, which terms fit or a held
        // term's values at the LEDs (what each LED's fit holds) changed (a request superseded before it finished leaves them
        // due). The LED-averaged model: every time (it follows every edit).
        string key = $"{data.GetHashCode()}|{el.Kind}|{el.Concept}|" + string.Join(",", el.ActiveTerms.Select(t => t.Active().Any(p => p.Fit)
            ? t.Key + "1"
            : t.Key + "0" + string.Concat(el.LedWavelengths.Select((x, k) => ";" + t.Value(x, k, el).ToString("R", CultureInfo.InvariantCulture)))));
        if (force || key != _elementLedKey || ElementLedValues == null) _elementMeasuredDue = true;
        _elementLedKey = key;
        bool measured = _elementMeasuredDue;
        int seq = ++_elementLedSeq;
        _elementLedCts?.Cancel();   // superseded: it stops where it is
        var cts = _elementLedCts = new CancellationTokenSource();
        var token = cts.Token;
        var copy = el.Clone();
        var w = data.Wavelengths.Where(double.IsFinite).ToArray();
        // With the LED bandwidth off the curve is the model itself at each wavelength: on a grid fine enough for its fringes
        // (3 nm would alias fast ones); band-averaged, every 3 nm follows it.
        var grid = w.Length == 0 ? Array.Empty<double>()
            : copy.LedBandwidth ? ConvolvedGrid(w.Min() - 10, w.Max() + 10) : ElementMuellerModel.SmoothGrid(copy, w.Min() - 10, w.Max() + 10);
        _ = Task.Run(() =>
        {
            ElementLedValues? m = null, c = null;
            try { if (measured) m = ElementFitter.PerLedValues(copy, data, token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Services.AppLog.Warn($"Element model: the per-LED values couldn't be computed: {ex.Message}"); }
            try { if (grid.Length > 0) c = ElementFitter.Convolved(copy, data, grid, token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Services.AppLog.Warn($"Element model: the LED-averaged model couldn't be computed: {ex.Message}"); }
            return (m, c);
        }).ContinueWith(t =>
        {
            // Superseded, or another model or measurement since: its values belong to neither.
            if (seq != _elementLedSeq || !ReferenceEquals(Element, el) || !ReferenceEquals(CurrentMueller, data)) return;
            if (measured)
            {
                ElementLedValues = t.Result.m;
                _elementMeasuredDue = false;
            }
            ElementConvolved = t.Result.c;
            ElementChanged?.Invoke(this, EventArgs.Empty);
            MuellerModelChanged?.Invoke(this, EventArgs.Empty);   // the Mueller views' smooth curve is the LED-averaged model
        }, TaskSchedulerExtensions.FromCurrentSynchronizationContextOrDefault());
    }

    private bool _elementMeasuredDue;

    /// <summary>The wavelengths of the LED-averaged model curve (with the LED bandwidth on): every 3 nm.</summary>
    private static double[] ConvolvedGrid(double lo, double hi)
    {
        int n = Math.Max(2, (int)Math.Ceiling((hi - lo) / 3) + 1);
        return Enumerable.Range(0, n).Select(i => lo + (hi - lo) * i / (n - 1)).ToArray();
    }

    /// <summary>The model as an LED would read it, centred anywhere (<see cref="ElementFitter.Convolved"/>): each wavelength's
    /// band-averaged matrix, its own terms and depolarization index; null until computed (in the background after a generate).</summary>
    public ElementLedValues? ElementConvolved { get; private set; }

    /// <summary>Fits the element model to the current Mueller matrix measurement (a copy on a worker; the values are written
    /// back here, notifying). RMSE ×1000 like every other fit.</summary>
    public async Task<FitOutcome> FitElementAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var el = Element;
        var data = CurrentMueller;
        if (el == null) return new FitOutcome(false, double.NaN, Array.Empty<(string, double)>());
        // One at a time: a second fit would take the first one's Cancel and write over its result.
        if (_elementFitCts != null)
        {
            ElementFitMessage = "A fit is already running.";
            ElementChanged?.Invoke(this, EventArgs.Empty);
            return new FitOutcome(false, ElementRmse * 1000, Array.Empty<(string, double)>());
        }
        if (data == null)
        {
            var none = new FitOutcome(false, double.NaN, Array.Empty<(string, double)>());
            ElementFitMessage = "Open or measure a Mueller matrix measurement to fit the element model to.";
            ElementChanged?.Invoke(this, EventArgs.Empty);
            return none;
        }
        int ledsBefore = el.LedWavelengths.Length;
        el.SetLeds(data.Wavelengths);
        if (el.LedWavelengths.Length != ledsBefore) ModelChanged?.Invoke(this, EventArgs.Empty);   // new per-LED parameters: editors rebuild
        CaptureSnapshot("Before fit", ElementRmse * 1000);
        var work = el.Clone();
        string started = ElementJson(el);   // what the fit started from (an edit while it runs drops its result)
        ElementFitResult result;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _elementFitCts = cts;
        var token = cts.Token;
        try
        {
            result = await Task.Run(() => ElementFitter.Fit(work, data, token, progress), token);
        }
        catch (OperationCanceledException)
        {
            _pendingUndoLabel = null;   // nothing changed: the next edit isn't the fit's undo step
            ElementFitMessage = "Fit cancelled; the model is unchanged.";
            ElementChanged?.Invoke(this, EventArgs.Empty);
            return new FitOutcome(false, ElementRmse * 1000, Array.Empty<(string, double)>());
        }
        catch (Exception ex)
        {
            _pendingUndoLabel = null;
            ElementFitMessage = $"Fit failed: {ex.Message}";
            ElementChanged?.Invoke(this, EventArgs.Empty);
            return new FitOutcome(false, ElementRmse * 1000, Array.Empty<(string, double)>());
        }
        finally
        {
            if (ReferenceEquals(_elementFitCts, cts)) _elementFitCts = null;
            cts.Dispose();
        }
        // The model or the measurement changed while it ran (another model, an undo, a new measurement): its values belong to
        // neither, so they're dropped.
        if (!ReferenceEquals(Element, el) || !ReferenceEquals(CurrentMueller, data))
        {
            _pendingUndoLabel = null;
            ElementFitMessage = "The model or the measurement changed during the fit; its result was dropped. Fit again.";
            ElementChanged?.Invoke(this, EventArgs.Empty);
            return new FitOutcome(false, double.NaN, Array.Empty<(string, double)>());
        }
        // Edited while it ran (a value, a Fit, a mode, an option): the fit's values belong to the model as it was.
        if (ElementJson(el) != started)
        {
            _pendingUndoLabel = null;
            ElementFitMessage = "The model was edited during the fit; its result was dropped. Fit again.";
            ElementChanged?.Invoke(this, EventArgs.Empty);
            return new FitOutcome(false, double.NaN, Array.Empty<(string, double)>());
        }
        bool fitted = result.Succeeded && result.Parameters > 0;   // with nothing set to Fit there was no fit
        if (fitted)
        {
            CopyElementValues(work, el);
            _elementSearches = result.Searches;
            _elementSearchesFor = el;
        }
        else
        {
            _pendingUndoLabel = null;
        }
        ElementFitMessage = fitted
            ? $"{el.Name} fit: RMSE {result.Rmse * 1000:0.000} (×1000), {result.Parameters} parameters, {result.Points} elements."
            : result.Message;
        _elementLedKey = null;
        GenerateElement();
        var outcome = new FitOutcome(fitted, result.Rmse * 1000, result.Values, result.Errors90);
        CaptureSnapshot("After fit", outcome.Mse);
        _lastOutcome = outcome;
        FitCompleted?.Invoke(this, outcome);
        return outcome;
    }

    /// <summary>Where an element fit reports its progress (the app shows it as the fit status); null: nowhere.</summary>
    public IProgress<string>? ElementFitProgress { get; set; }

    private CancellationTokenSource? _elementFitCts;

    /// <summary>An element fit is running (Cancel stops it: <see cref="CancelElementFit"/>).</summary>
    public bool IsElementFitRunning => _elementFitCts != null;

    /// <summary>Stops a running element fit (its search included); the model is left as it was.</summary>
    public void CancelElementFit() => _elementFitCts?.Cancel();

    /// <summary>What the last element fit said (or why it didn't run).</summary>
    public string ElementFitMessage { get; private set; } = "";

    /// <summary>Copies the values a fit varied (the fitted parameters of the active terms) of <paramref name="from"/> into the
    /// live model, notifying each changed parameter (the editor follows); every other value stays as it is.</summary>
    private static void CopyElementValues(ElementModel from, ElementModel to)
    {
        var active = from.ActiveTerms.ToList();
        for (int i = 0; i < from.Terms.Count && i < to.Terms.Count; i++)
        {
            var a = from.Terms[i];
            var b = to.Terms[i];
            if (!active.Contains(a)) continue;
            var fitted = a.Active().Where(p => p.Fit).ToHashSet();
            Copy(a.Constant, b.Constant, fitted);
            Copy(a.C0, b.C0, fitted);
            Copy(a.C1, b.C1, fitted);
            Copy(a.C2, b.C2, fitted);
            Copy(a.Amplitude, b.Amplitude, fitted);
            Copy(a.Peaks, b.Peaks, fitted);
            Copy(a.Phase, b.Phase, fitted);
            for (int k = 0; k < a.PerLed.Count && k < b.PerLed.Count; k++) Copy(a.PerLed[k], b.PerLed[k], fitted);
        }

        static void Copy(Parameter? src, Parameter? dst, HashSet<Parameter> fitted)
        {
            if (src != null && dst != null && fitted.Contains(src) && dst.Value != src.Value) dst.Value = src.Value;
        }
    }

    /// <summary>The element model as text, every mode, option, value, bound and Fit flag (to tell whether it was edited).</summary>
    private static string ElementJson(ElementModel el) => JsonConvert.SerializeObject(el);

    /// <summary>Changes a term's mode (carrying its values over) as one undo step, and regenerates.</summary>
    public void SetElementTermMode(ElementTerm term, TermMode mode)
    {
        var el = Element;
        if (el == null || term.Mode == mode) return;
        CaptureSnapshot($"Before {term.Label} {mode}", ElementRmse * 1000);
        if (term.Key == ElementModel.AxisKey) KeepSharedPeaks(el);   // the axis leaving fringes ends the share
        term.SetMode(mode, el);
        ModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateElement();
    }

    /// <summary>Changes the polarizer's concept as one undo step, and regenerates.</summary>
    public void SetElementConcept(PolarizerConcept concept)
    {
        var el = Element;
        if (el == null || el.Kind != ElementKind.Polarizer || el.Concept == concept) return;
        CaptureSnapshot($"Before {ElementModel.ConceptName(concept)}", ElementRmse * 1000);
        el.EnsureTerms();   // a polarizer made before this concept existed gets its terms
        el.Concept = concept;
        ModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateElement();
    }

    /// <summary>Sets one of the element model's options (bandwidth, shared peaks, fringe range) as one undo step, and
    /// regenerates.</summary>
    public void SetElementOptions(bool? ledBandwidth = null, bool? sharePeaks = null, double? fringeLo = null, double? fringeHi = null)
    {
        var el = Element;
        if (el == null) return;
        bool bandwidth = ledBandwidth is { } b && b != el.LedBandwidth;
        bool structure = sharePeaks is { } sp && sp != el.SharePeaks;   // the rotary power's Peaks cell comes or goes
        bool range = fringeLo is { } lo && fringeHi is { } hi && hi > lo && lo > 0 && (lo != el.FringeLoNm || hi != el.FringeHiNm);
        if (!bandwidth && !structure && !range) return;   // nothing changes: no undo step
        CaptureSnapshot("Before element options", ElementRmse * 1000);
        if (bandwidth) el.LedBandwidth = ledBandwidth.GetValueOrDefault();
        if (structure && sharePeaks == false) KeepSharedPeaks(el);
        if (structure) el.SharePeaks = sharePeaks.GetValueOrDefault();
        if (range)
        {
            el.FringeLoNm = fringeLo.GetValueOrDefault();
            el.FringeHiNm = fringeHi.GetValueOrDefault();
        }
        // Only a change of structure rebuilds the editors (a rebuild would take the range box out from under the typing).
        if (structure) ModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateElement();
        RecordUndoPoint();   // its own undo step (without ModelChanged nothing else records one)
    }

    /// <summary>Before the rotary power stops following the fast axis's Peaks: it takes them as its own, so its fringes stay
    /// as they were (its own Peaks may be stale).</summary>
    private static void KeepSharedPeaks(ElementModel el)
    {
        if (el.Term(ElementModel.RotationKey) is { } rot && el.PeaksFollow(rot) is { } src) rot.Peaks.Value = src.Peaks.Value;
    }

    /// <summary>The element model as the Mueller views draw it: at the LEDs (band-averaged) or, smooth, over the measurement's
    /// range as an LED centred at each wavelength would read it (<see cref="ElementConvolved"/>).</summary>
    private IMuellerModel? ElementMuellerModelFor(bool smooth)
    {
        var el = Element;
        var data = CurrentMueller;
        if (el == null || data == null) return null;
        try
        {
            // The smooth curve is the LED-averaged model (what an LED at each wavelength would read: the measurement is
            // LED-averaged too); until it has been computed for the current model, the model at the LEDs.
            if (smooth && ElementConvolved is { Matrices: { Length: > 1 } mats } cv) return ElementMuellerModel.FromMatrices(cv.Wavelengths, mats);
            return ElementMuellerModel.AtLeds(el, data);
        }
        catch
        {
            return null;
        }
    }
}

internal static class TaskSchedulerExtensions
{
    public static TaskScheduler FromCurrentSynchronizationContextOrDefault() =>
        SynchronizationContext.Current != null ? TaskScheduler.FromCurrentSynchronizationContext() : TaskScheduler.Default;
}
