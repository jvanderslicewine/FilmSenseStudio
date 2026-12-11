#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Services;
using Newtonsoft.Json;

namespace FilmSenseStudio.ViewModels;

/// <summary>Which part of the dispersion is included when fitting to reference.</summary>
public enum DispersionFitTarget
{
    All = 0,
    Eps1Only = 1,
    Eps2Only = 2,
}

/// <summary>One oscillator row in the editor (enable + editable parameters).</summary>
public sealed class OscEditorRow : ObservableObject
{
    public OscillatorBase Osc { get; }
    public ObservableCollection<ParamRowViewModel> Params { get; } = new();
    public Action Changed;

    public OscEditorRow(OscillatorBase osc)
    {
        Osc = osc;
        foreach (var p in osc.Parameters)
        {
            var row = new ParamRowViewModel(p) { Edited = () => Changed?.Invoke() };
            Params.Add(row);
        }
    }

    public string TypeLabel => Osc.Label;

    public bool Enabled
    {
        get => Osc.Enabled;
        set { if (Osc.Enabled != value) { Osc.Enabled = value; OnPropertyChanged(); Changed?.Invoke(); } }
    }
}

/// <summary>
/// View model for the visual Oscillator dispersion editor. Holds a working <see cref="OscillatorModel"/>
/// and a reference material; exposes background + oscillator editing and a fit-to-reference.
/// </summary>
public sealed partial class OscillatorEditorViewModel : ObservableObject
{
    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        TypeNameHandling = TypeNameHandling.All,
        SerializationBinder = new LegacyTypeBinder(),   // the engine's classes keep their saved "$type" names
    };
    public const double DefaultBroadeningEv = 0.3;

    /// <summary>
    /// Peak-tipping exponent for the Tauc-Lorentz gap handle: as the gap nears the resonance the peak grows
    /// as (E0-Eg)_old/(E0-Eg)_new raised to this power, with broadening held fixed. 0.59 is calibrated to
    /// the reference forward model (Eg 3.151->3.20 at C=0.475 reproduces its peak/amplitude to ~1%).
    /// </summary>
    private const double TippingExponent = 0.59;

    private readonly double[] _wavelengths;
    /// <summary>The measured wavelengths (nm), when the caller has them: an n,k table fitted at a few LEDs is read there.</summary>
    private readonly double[] _measured;
    private readonly IMaterialModel _reference;
    private readonly string _initialJson;
    private readonly List<string> _undo = new();
    /// <summary>Shift-click dropped oscillators: amplitude set once to reference, then user-controlled only.</summary>
    private readonly HashSet<OscillatorBase> _manualAmplitudeOscillators = new();

    public OscillatorModel Working { get; private set; }

    public ObservableCollection<ParamRowViewModel> Background { get; } = new();
    public ObservableCollection<OscEditorRow> Oscillators { get; } = new();

    [ObservableProperty]
    private OscEditorRow _selectedOscillator;

    [ObservableProperty]
    private string _mseText = "RMSE vs reference: -";

    [ObservableProperty]
    private DispersionFitTarget _fitTarget = DispersionFitTarget.All;

    /// <summary>ComboBox binding helper for <see cref="FitTarget"/>.</summary>
    public int FitTargetIndex
    {
        get => (int)FitTarget;
        set => FitTarget = (DispersionFitTarget)Math.Clamp(value, 0, 2);
    }

    partial void OnFitTargetChanged(DispersionFitTarget value)
    {
        OnPropertyChanged(nameof(FitTargetIndex));
        RaiseChanged();
    }

    /// <summary>Raised whenever the dispersion changes (for plot refresh).</summary>
    public event Action Changed;

    /// <param name="createFresh">
    /// When true, the working model starts empty (default background, no oscillators) while the
    /// original material is kept as the reference overlay. When false, an existing Oscillator is cloned.
    /// </param>
    public OscillatorEditorViewModel(IMaterialModel original, double[] wavelengths, bool createFresh = false,
        double[] measuredWavelengths = null)
    {
        _wavelengths = wavelengths is { Length: > 0 } ? wavelengths : new[] { 250.0, 500.0, 750.0, 1000.0 };
        _measured = measuredWavelengths;
        _reference = original?.DeepClone<IMaterialModel>();

        Working = createFresh
            ? new OscillatorModel(new OscillatorParameters())
            : original is OscillatorModel g
                ? g.DeepClone<OscillatorModel>()
                : new OscillatorModel(new OscillatorParameters());

        _initialJson = JsonConvert.SerializeObject(Working, JsonSettings);

        BuildRows();
    }

    private void BuildRows()
    {
        Background.Clear();
        Oscillators.Clear();

        var bg = Working.Params.Background;
        foreach (var p in new[] { bg.Einf, bg.UVAmp, bg.UVEn, bg.IRAmp })
            Background.Add(new ParamRowViewModel(p) { Edited = RaiseChanged });

        foreach (var osc in Working.Params.Oscillators)
            AddRow(osc);
    }

    /// <summary>Undoes one step (e.g. the last fit). Falls back to the initial state if no history.</summary>
    public void Reset()
    {
        string json;
        if (_undo.Count > 0)
        {
            json = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
        }
        else
        {
            json = _initialJson;
        }

        RestoreFrom(json);
    }

    private void RestoreFrom(string json)
    {
        var fitFlags = CaptureFitFlags();

        var restored = JsonConvert.DeserializeObject<OscillatorModel>(json, JsonSettings);
        if (restored == null) return;
        Working = restored;
        _manualAmplitudeOscillators.Clear();
        SelectedOscillator = null;
        BuildRows();
        ApplyFitFlags(fitFlags);
        SelectedOscillator = Oscillators.LastOrDefault();
        RaiseChanged();
    }

    /// <summary>Checks or unchecks Fit on every background and oscillator parameter.</summary>
    public void SetAllFitFlags(bool enabled)
    {
        foreach (var p in AllParameters())
            p.Fit = enabled;
        RefreshAllParameterRows();
    }

    private Dictionary<string, bool> CaptureFitFlags()
    {
        var dict = new Dictionary<string, bool>();
        foreach (var (key, p) in EnumerateParametersKeyed())
            dict[key] = p.Fit;
        return dict;
    }

    private void ApplyFitFlags(Dictionary<string, bool> flags)
    {
        if (flags == null || flags.Count == 0) return;
        foreach (var (key, p) in EnumerateParametersKeyed())
        {
            if (flags.TryGetValue(key, out bool fit))
                p.Fit = fit;
        }
        RefreshAllParameterRows();
    }

    private void RefreshAllParameterRows()
    {
        foreach (var row in Background) row.Refresh();
        foreach (var orow in Oscillators)
            foreach (var row in orow.Params) row.Refresh();
    }

    private IEnumerable<(string Key, Parameter Param)> EnumerateParametersKeyed()
    {
        var bg = Working.Params.Background;
        yield return ("Background.Einf", bg.Einf);
        yield return ("Background.UVAmp", bg.UVAmp);
        yield return ("Background.UVEn", bg.UVEn);
        yield return ("Background.IRAmp", bg.IRAmp);

        for (int i = 0; i < Working.Params.Oscillators.Count; i++)
        {
            var osc = Working.Params.Oscillators[i];
            string label = osc.Label?.Replace(" ", "") ?? "Osc";
            foreach (var p in osc.Parameters)
                yield return ($"Osc.{i}.{label}.{p.Name}", p);
        }
    }

    private void PushUndo()
    {
        _undo.Add(JsonConvert.SerializeObject(Working, JsonSettings));
        while (_undo.Count > 10) _undo.RemoveAt(0);
    }

    public IReadOnlyList<double> Wavelengths => _wavelengths;

    // ---- Draggable fit window -------------------------------------------
    // When set (not NaN), the fit + MSE-vs-reference only consider wavelengths inside
    // [FitMinWl, FitMaxWl]. The displayed dispersion (ComputeEps) is always full-range.
    public double FitMinWl { get; private set; } = double.NaN;
    public double FitMaxWl { get; private set; } = double.NaN;

    /// <summary>Sets the fit window (nm), ordered and clamped into the measured wavelength span.</summary>
    public void SetFitRange(double a, double b)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b)) return;
        double lo = Math.Min(a, b);
        double hi = Math.Max(a, b);
        if (_wavelengths.Length > 0)
        {
            double dataMin = _wavelengths.Min();
            double dataMax = _wavelengths.Max();
            lo = Clamp(lo, dataMin, dataMax);
            hi = Clamp(hi, dataMin, dataMax);
        }

        if (hi <= lo) return;
        // No-op when unchanged so a zoom -> SetFitRange -> redraw -> zoom-sync cycle can't loop.
        if (Math.Abs(lo - FitMinWl) < 1e-6 && Math.Abs(hi - FitMaxWl) < 1e-6) return;
        FitMinWl = lo;
        FitMaxWl = hi;
        RaiseChanged();
    }

    /// <summary>Clears the fit window (full range).</summary>
    public void ClearFitRange()
    {
        if (double.IsNaN(FitMinWl) && double.IsNaN(FitMaxWl)) return;
        FitMinWl = double.NaN;
        FitMaxWl = double.NaN;
        RaiseChanged();
    }

    /// <summary>True when wavelength index <paramref name="i"/> is inside the active fit window (or no window).</summary>
    private bool InFitWindow(int i)
    {
        if (double.IsNaN(FitMinWl) || double.IsNaN(FitMaxWl)) return true;
        if (i < 0 || i >= _wavelengths.Length) return true;
        double w = _wavelengths[i];
        return w >= FitMinWl && w <= FitMaxWl;
    }

    public void AddTaucLorentz(double? enEv = null, double? brEv = null)
    {
        double en = enEv is double e && e > 0 ? e : 3.0;
        double eg = Math.Max(0.1, Math.Min(1.5, en - 0.5));
        double br = brEv is double b && b > 0 ? Clamp(b, 0.01, 1000) : DefaultBroadeningEv;
        var osc = new TaucLorentzOscillator(amp: 20, br: br, en: en, eg: eg, enabled: true);
        Working.Params.Oscillators.Add(osc);
        AddRow(osc);
        RaiseChanged();
    }

    public void AddGaussian(double? enEv = null, double? brEv = null)
    {
        double en = enEv is double e && e > 0 ? e : 3.0;
        double br = brEv is double b && b > 0 ? Clamp(b, 0.01, 1000) : DefaultBroadeningEv;
        var osc = new GaussianOscillator(amp: 1, br: br, en: en, enabled: true);
        Working.Params.Oscillators.Add(osc);
        AddRow(osc);
        RaiseChanged();
    }

    public void AddLorentz(double? enEv = null, double? brEv = null)
    {
        double en = enEv is double e && e > 0 ? e : 3.0;
        double br = brEv is double b && b > 0 ? Clamp(b, 0.01, 1000) : DefaultBroadeningEv;
        var osc = new LorentzOscillator(amp: 1.0, br: br, en: en, enabled: true);
        Working.Params.Oscillators.Add(osc);
        AddRow(osc);
        RaiseChanged();
    }

    /// <summary>Adds a Drude free-carrier term (plasma energy Ep + broadening Br in eV; no peak energy).</summary>
    public void AddDrude()
    {
        var osc = new DrudeOscillator(ep: 9.0, br: 0.1, enabled: true);
        Working.Params.Oscillators.Add(osc);
        AddRow(osc);
        RaiseChanged();
    }

    /// <summary>
    /// After at least one oscillator exists, Shift+click on eps-2 drops a new one at the clicked
    /// wavelength with broadening <see cref="DefaultBroadeningEv"/> eV and amplitude matched once to
    /// the reference curve at that point.
    /// </summary>
    public bool DropOscillatorAtReference(double wavelengthNm, double brEv = DefaultBroadeningEv)
    {
        if (Oscillators.Count == 0 || !HasReference || wavelengthNm <= 0) return false;

        brEv = Clamp(brEv, 0.01, 1000);
        double enEv = 1240.0 / wavelengthNm;
        int idx = NearestWavelengthIndex(wavelengthNm);

        var (_, e2Before) = ComputeEps(Working);
        double beforeAtX = idx >= 0 && idx < e2Before.Length ? e2Before[idx] : 0.0;
        var (_, refE2) = ReferenceEps();
        double refAtX = idx >= 0 && idx < refE2.Length ? refE2[idx] : beforeAtX;
        double needed = refAtX - beforeAtX;

        var osc = CreateOscillatorFromTemplate(enEv, brEv);
        Working.Params.Oscillators.Add(osc);

        var (_, de2AtX) = osc.EvaluateEpsilon(enEv);
        SetOscillatorAmplitudeForContribution(osc, needed, de2AtX);

        _manualAmplitudeOscillators.Add(osc);
        AddRow(osc);
        RaiseChanged();
        return true;
    }

    public bool CanShiftClickDrop => Oscillators.Count > 0 && HasReference;

    private OscillatorBase CreateOscillatorFromTemplate(double enEv, double brEv)
    {
        enEv = Clamp(enEv, 0.01, 15.0);
        brEv = Clamp(brEv, 0.01, 1000);
        var source = SelectedOscillator?.Osc ?? Oscillators.LastOrDefault()?.Osc;

        if (source is TaucLorentzOscillator)
        {
            double eg = Math.Max(0.1, Math.Min(1.5, enEv - 0.5));
            return new TaucLorentzOscillator(amp: 1, br: brEv, en: enEv, eg: eg, enabled: true);
        }

        if (source is LorentzOscillator)
            return new LorentzOscillator(amp: 1, br: brEv, en: enEv, enabled: true);

        return new GaussianOscillator(amp: 1, br: brEv, en: enEv, enabled: true);
    }

    private static void SetOscillatorAmplitudeForContribution(OscillatorBase osc, double needed, double de2AtX)
    {
        if (de2AtX <= 1e-12 || needed <= 0) return;

        switch (osc)
        {
            case TaucLorentzOscillator tl:
                tl.Amp.Value = Clamp(tl.Amp.Value * (needed / de2AtX), tl.Amp.Min, tl.Amp.Max);
                break;
            case GaussianOscillator ga:
                ga.Amp.Value = Clamp(ga.Amp.Value * (needed / de2AtX), ga.Amp.Min, ga.Amp.Max);
                break;
            case LorentzOscillator lo:
                lo.Amp.Value = Clamp(lo.Amp.Value * (needed / de2AtX), lo.Amp.Min, lo.Amp.Max);
                break;
        }
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (SelectedOscillator == null) return;
        _manualAmplitudeOscillators.Remove(SelectedOscillator.Osc);
        Working.Params.Oscillators.Remove(SelectedOscillator.Osc);
        Oscillators.Remove(SelectedOscillator);
        SelectedOscillator = Oscillators.LastOrDefault();
        RaiseChanged();
    }

    private void AddRow(OscillatorBase osc)
    {
        var row = new OscEditorRow(osc) { Changed = RaiseChanged };
        Oscillators.Add(row);
        SelectedOscillator = row;
    }

    /// <summary>Sets the selected oscillator's peak energy (from wavelength nm) and optionally amplitude.</summary>
    public void SetSelectedPeakFromPlot(double wavelengthNm, double amplitude)
    {
        if (SelectedOscillator == null || wavelengthNm <= 0) return;

        bool manualAmp = _manualAmplitudeOscillators.Contains(SelectedOscillator.Osc);
        double en = 1240.0 / wavelengthNm;
        switch (SelectedOscillator.Osc)
        {
            case TaucLorentzOscillator tl:
                double e0New = Clamp(en, tl.En.Min, tl.En.Max);
                tl.En.Value = e0New;
                // Enforce the normal-model restriction Eg < E0: if the resonance moved down toward (or past)
                // the gap, drag the gap along so it stays just below E0. Keep C < 2·E0 the same way — when
                // E0 drops enough that the broadening would exceed the limit, the broadening reduces.
                double tlMargin = Math.Max(1e-3, 1e-3 * e0New);
                if (tl.Eg.Value > e0New - tlMargin)
                    tl.Eg.Value = Clamp(e0New - tlMargin, tl.Eg.Min, tl.Eg.Max);
                if (tl.Br.Value > 2 * e0New - tlMargin)
                    tl.Br.Value = Clamp(2 * e0New - tlMargin, tl.Br.Min, tl.Br.Max);
                // amplitude here is the eps2 value at the dragged peak. Tauc-Lorentz Amp is not the
                // peak height (the lineshape, incl. the Eg cutoff, scales it), so convert via the
                // unit-amplitude peak so the curve's peak follows the handle regardless of Eg.
                if (!manualAmp && amplitude > 0)
                    tl.Amp.Value = Clamp(AmpForTaucLorentzPeak(tl, amplitude), tl.Amp.Min, tl.Amp.Max);
                break;
            case GaussianOscillator ga:
                ga.En.Value = Clamp(en, ga.En.Min, ga.En.Max);
                if (!manualAmp && amplitude > 0)
                    ga.Amp.Value = Clamp(amplitude, ga.Amp.Min, ga.Amp.Max);
                break;
            case LorentzOscillator lo:
                lo.En.Value = Clamp(en, lo.En.Min, lo.En.Max);
                // Lorentz Amp is not the peak height; convert via the unit-amplitude peak so the curve's
                // peak follows the handle (same approach as Tauc-Lorentz).
                if (!manualAmp && amplitude > 0)
                {
                    double unit = LorentzUnitPeakEps2(lo.En.Value, lo.Br.Value);
                    if (unit > 1e-12) lo.Amp.Value = Clamp(amplitude / unit, lo.Amp.Min, lo.Amp.Max);
                }
                break;
            case DrudeOscillator dr:
                // No resonance energy: scale Ep so the Drude curve passes through the dragged (E, eps2);
                // remember the drag wavelength so the handle stays under the pointer.
                _drudeHandleWl = wavelengthNm;
                if (amplitude > 0)
                {
                    double eg = Math.Max(dr.Br.Value, 1e-12); // broadening energy (eV)
                    double ep2 = amplitude * en * (en * en + eg * eg) / Math.Max(eg, 1e-12);
                    if (ep2 > 0) dr.Ep.Value = Clamp(Math.Sqrt(ep2), dr.Ep.Min, dr.Ep.Max);
                }
                break;
        }

        foreach (var p in SelectedOscillator.Params) p.Refresh();
        RaiseChanged();
    }

    /// <summary>Adjusts amplitude only (for shift-click dropped oscillators via the peak handle).</summary>
    public void SetSelectedAmplitudeFromPlot(double amplitude)
    {
        if (SelectedOscillator == null || amplitude <= 0) return;
        if (!_manualAmplitudeOscillators.Contains(SelectedOscillator.Osc)) return;

        switch (SelectedOscillator.Osc)
        {
            case TaucLorentzOscillator tl:
                tl.Amp.Value = Clamp(AmpForTaucLorentzPeak(tl, amplitude), tl.Amp.Min, tl.Amp.Max);
                break;
            case GaussianOscillator ga:
                ga.Amp.Value = Clamp(amplitude, ga.Amp.Min, ga.Amp.Max);
                break;
            case LorentzOscillator lo:
            {
                double unit = LorentzUnitPeakEps2(lo.En.Value, lo.Br.Value);
                if (unit > 1e-12) lo.Amp.Value = Clamp(amplitude / unit, lo.Amp.Min, lo.Amp.Max);
                break;
            }
            default:
                return;
        }

        foreach (var p in SelectedOscillator.Params) p.Refresh();
        RaiseChanged();
    }

    /// <summary>The oscillator networks are bundled: Auto Osc finds the oscillator set with them.</summary>
    public static bool AiAutoOscAvailable => OscillatorAiService.IsAvailable;

    /// <summary>
    /// Auto Osc by the oscillator networks (<see cref="OscillatorAiService"/>): finds the oscillator set for the
    /// reference inside the fit window (the visible wavelengths) and replaces the working model with it; every
    /// parameter of the set is marked Fit. False when it could not run (no networks, no reference, or data outside
    /// their range): the caller then offers the Gaussian placement. Reset undoes it.
    /// </summary>
    public async Task<bool> AutoPlaceOscillatorsAiAsync()
    {
        if (_reference == null || !OscillatorAiService.IsAvailable) return false;
        var wl = AiWavelengths();
        if (wl.Length < 4) return false;

        var (n, k, _) = _reference.CalculateOpticalConstants(wl);
        var eps1 = new double[wl.Length];
        var eps2 = new double[wl.Length];
        for (int i = 0; i < wl.Length; i++)
        {
            eps1[i] = n[i] * n[i] - k[i] * k[i];
            eps2[i] = 2.0 * n[i] * k[i];
        }

        var result = await Task.Run(() => OscillatorAiService.Run(wl, eps1, eps2));
        if (result?.Best?.Model == null) return false;

        PushUndo();
        Working = new OscillatorModel(result.Best.Model);
        _manualAmplitudeOscillators.Clear();
        FitTarget = DispersionFitTarget.All;
        SelectedOscillator = null;
        BuildRows();
        SelectedOscillator = Oscillators.LastOrDefault();
        RaiseChanged();
        return true;
    }

    /// <summary>
    /// The wavelengths the networks read the reference at, inside the fit window: the editor's grid, or, for an n,k
    /// table that holds nothing between a few wavelengths (an n,k fit at the LEDs: between them it is only
    /// interpolation), those wavelengths themselves (<see cref="OscillatorAiService.SparseNodes"/>).
    /// </summary>
    private double[] AiWavelengths()
    {
        if (_wavelengths.Length == 0) return Array.Empty<double>();
        // The outer limit is the data's own span: the grid steps from the first measured wavelength and stops short
        // of the last one, which must still be read. A window edge at the end of the grid is no edge.
        double gridMin = _wavelengths.Min(), gridMax = _wavelengths.Max();
        double min = gridMin, max = gridMax;
        foreach (double w in _measured ?? Array.Empty<double>())
        {
            if (!double.IsFinite(w) || w <= 0) continue;
            min = Math.Min(min, w);
            max = Math.Max(max, w);
        }
        double lo = double.IsNaN(FitMinWl) || FitMinWl <= gridMin + 1e-6 ? min : FitMinWl;
        double hi = double.IsNaN(FitMaxWl) || FitMaxWl >= gridMax - 1e-6 ? max : FitMaxWl;
        bool InWindow(double w) => w >= lo - 1e-6 && w <= hi + 1e-6;

        // a few known points: those in the window, or all of the data's span when the window holds too few to place anything
        var known = OscillatorAiService.SparseNodes(_reference, _measured)?.Where(w => w >= min - 1e-6 && w <= max + 1e-6).ToArray();
        if (known is { Length: >= 4 })
        {
            var seen = known.Where(InWindow).ToArray();
            return seen.Length >= 4 ? seen : known;
        }
        return _wavelengths.Where(InWindow).ToArray();
    }

    /// <summary>
    /// Auto-places Gaussian oscillators to reproduce the reference eps-2, marching from the
    /// transparent band [<paramref name="transparentMinNm"/>, <paramref name="transparentMaxNm"/>]
    /// toward the UV. Sequence: (1) clear oscillators and run the progressive engine in "eps-2 only"
    /// mode; (2) switch to "eps-1 only" and fit the background Einf, then UVAmp, then UVEn (always
    /// optimized and kept, so n/eps-1 is correct, not just k/eps-2); (3) leave the fit target on "All".
    /// Reset/undo restores the prior state. Returns the number of oscillators placed.
    /// </summary>
    public int AutoPlaceOscillators(double transparentMinNm, double transparentMaxNm, double brEv = DefaultBroadeningEv)
    {
        if (_reference == null || _wavelengths.Length == 0) return 0;
        if (transparentMinNm <= 0 || transparentMaxNm <= 0) return 0;
        if (transparentMaxNm < transparentMinNm) (transparentMinNm, transparentMaxNm) = (transparentMaxNm, transparentMinNm);

        double dataMinNm = _wavelengths.Min();
        // transparentMinNm = absorption edge (march start), transparentMaxNm = reddest fit anchor,
        // march out to the data's bluest wavelength.
        return AutoPlaceOscillatorsCore(
            marchStartEv: 1240.0 / transparentMinNm,
            marchMaxEv: 1240.0 / dataMinNm,
            fitLowEv: 1240.0 / transparentMaxNm,
            brEv);
    }

    /// <summary>
    /// Auto-places oscillators using the draggable FIT WINDOW as the absorbing region. The absorption
    /// edge = FitMaxWl (reddest absorbing wavelength), the reddest fit anchor = the data's longest
    /// wavelength, and the march's blue extent is limited to FitMinWl. When the window is unset, this
    /// is equivalent to marching the whole data span.
    /// </summary>
    public int AutoPlaceOscillatorsInFitRange(double brEv = DefaultBroadeningEv)
    {
        if (_reference == null || _wavelengths.Length == 0) return 0;

        double dataMinNm = _wavelengths.Min();
        double dataMaxNm = _wavelengths.Max();
        double edgeNm = double.IsNaN(FitMaxWl) ? dataMaxNm : FitMaxWl;
        double blueNm = Math.Max(dataMinNm, double.IsNaN(FitMinWl) ? dataMinNm : FitMinWl);
        if (edgeNm <= 0 || blueNm <= 0) return 0;

        return AutoPlaceOscillatorsCore(
            marchStartEv: 1240.0 / edgeNm,
            marchMaxEv: 1240.0 / blueNm,
            fitLowEv: 1240.0 / dataMaxNm,
            brEv);
    }

    private int AutoPlaceOscillatorsCore(double marchStartEv, double marchMaxEv, double fitLowEv, double brEv)
    {
        if (!(brEv > 0)) brEv = DefaultBroadeningEv;

        PushUndo();

        // Stage 1: eps-2 only - place oscillators.
        FitTarget = DispersionFitTarget.Eps2Only;
        Working.Params.Oscillators.Clear();
        _manualAmplitudeOscillators.Clear();

        int m = _wavelengths.Length;
        var (_, refE2) = ReferenceEps();

        // Energy-ascending arrays (sort by descending wavelength = ascending energy).
        var order = Enumerable.Range(0, m).OrderByDescending(i => _wavelengths[i]).ToArray();
        var energies = new double[m];
        var refEps2 = new double[m];
        for (int t = 0; t < m; t++)
        {
            int i = order[t];
            energies[t] = 1240.0 / _wavelengths[i];
            refEps2[t] = double.IsFinite(refE2[i]) ? refE2[i] : 0.0;
        }

        int placed = AutoOscillatorBuilder.Build(Working.Params, energies, refEps2, fitLowEv, marchStartEv, marchMaxEv, brEv);

        // Stage 2: eps-1 only - progressive background fit (Einf -> UVAmp -> UVEn, 20% gate each).
        FitTarget = DispersionFitTarget.Eps1Only;
        FitBackgroundProgressive();

        // Stage 3: leave the target on All, ready for a combined fit.
        FitTarget = DispersionFitTarget.All;

        BuildRows();
        SelectedOscillator = Oscillators.LastOrDefault();
        RaiseChanged();
        return placed;
    }

    /// <summary>
    /// Fits the eps-1 background to the reference: Einf, then UVAmp, then UVEn, each via a
    /// coordinate-descent line search, and ALWAYS keeps the optimized value (and marks Fit). The line
    /// search only moves a term when it lowers the eps-1 MSE, so it never makes eps-1 worse and cannot
    /// run a UV pole into the data range (that raises the MSE). The model's oscillator eps-1
    /// (Kramers-Kronig) contribution is already included, so this fits the residual baseline. The
    /// auto-oscillator always finishes with this so n (eps-1) is correct, not just k (eps-2).
    /// </summary>
    private void FitBackgroundProgressive()
    {
        if (_reference == null) return;

        var bg = Working.Params.Background;
        bg.Einf.Fit = false;
        bg.UVAmp.Fit = false;
        bg.UVEn.Fit = false;

        double Eps1Mse()
        {
            var (e1, _) = ComputeEps(Working);
            var (r1, _) = ReferenceEps();
            int n = Math.Min(e1.Length, r1.Length);
            double s = 0; int c = 0;
            for (int i = 0; i < n; i++)
            {
                double d = e1[i] - r1[i];
                if (double.IsFinite(d)) { s += d * d; c++; }
            }

            return c > 0 ? s / c : double.NaN;
        }

        void TryParam(Parameter p)
        {
            double before = Eps1Mse();
            if (double.IsFinite(before) && before > 1e-30) OptimizeOne(p, Eps1Mse, before);
            p.Fit = true;   // always optimize and keep the background term
        }

        TryParam(bg.Einf);
        TryParam(bg.UVAmp);
        TryParam(bg.UVEn);
    }

    /// <summary>Coordinate-descent fit of Fit-enabled params to the reference dispersion.</summary>
    public void FitToReference()
    {
        if (_reference == null) return;

        var (refEps1, refEps2) = ComputeEps(_reference);
        var fitParams = CollectFitParametersForTarget(FitTarget);
        if (fitParams.Count == 0) return;

        PushUndo();

        double Mse()
        {
            var (e1, e2) = ComputeEps(Working);
            return ComputeMseSum(e1, e2, refEps1, refEps2, FitTarget);
        }

        double cur = Mse();
        for (int iter = 0; iter < 40; iter++)
        {
            double prev = cur;
            foreach (var p in fitParams)
                cur = OptimizeOne(p, Mse, cur);
            if ((prev - cur) / Math.Max(1e-12, prev) < 1e-6) break;
        }

        RefreshAllParameterRows();
        RaiseChanged();
    }

    /// <summary>
    /// Parameters eligible to move during a fit for the chosen target. eps-1 uses background
    /// only; eps-2 uses oscillators only; All uses every Fit-checked parameter.
    /// </summary>
    private List<Parameter> CollectFitParametersForTarget(DispersionFitTarget target)
    {
        var list = new List<Parameter>();
        switch (target)
        {
            case DispersionFitTarget.Eps1Only:
                foreach (var p in BackgroundParameters())
                    if (p.Fit) list.Add(p);
                break;
            case DispersionFitTarget.Eps2Only:
                foreach (var p in OscillatorParameters())
                    if (p.Fit) list.Add(p);
                break;
            default:
                foreach (var p in AllParameters())
                    if (p.Fit) list.Add(p);
                break;
        }

        return list;
    }

    private IEnumerable<Parameter> BackgroundParameters()
    {
        var bg = Working.Params.Background;
        yield return bg.Einf;
        yield return bg.UVAmp;
        yield return bg.UVEn;
        yield return bg.IRAmp;
    }

    private IEnumerable<Parameter> OscillatorParameters()
    {
        foreach (var osc in Working.Params.Oscillators)
            foreach (var p in osc.Parameters)
                yield return p;
    }

    /// <summary>
    /// Sum of squared eps residuals over the wavelengths INSIDE the active fit window (full range when
    /// no window is set). Drives <see cref="FitToReference"/> and <see cref="ComputeMseVsReference"/>.
    /// </summary>
    private double ComputeMseSum(
        double[] e1, double[] e2, double[] refE1, double[] refE2, DispersionFitTarget target)
    {
        double sum = 0;
        int count = 0;
        int n = Math.Min(Math.Min(e1.Length, e2.Length), Math.Min(refE1.Length, refE2.Length));
        for (int i = 0; i < n; i++)
        {
            if (!InFitWindow(i)) continue;
            if (target != DispersionFitTarget.Eps2Only)
            {
                double d1 = e1[i] - refE1[i];
                sum += d1 * d1;
                count++;
            }
            if (target != DispersionFitTarget.Eps1Only)
            {
                double d2 = e2[i] - refE2[i];
                sum += d2 * d2;
                count++;
            }
        }

        return count > 0 ? sum : double.NaN;
    }

    private static double OptimizeOne(Parameter p, Func<double> mseFn, double mseCur)
    {
        double orig = p.Value;
        double range = Math.Max(1e-12, p.Max - p.Min);

        foreach (double frac in new[] { 1e-2, 1e-3, 1e-4, 1e-5 })
        {
            double step = range * frac;
            if (step < 1e-12) continue;

            p.SetValueSilently(Math.Min(p.Max, orig + step));
            double msePlus = mseFn();
            p.SetValueSilently(Math.Max(p.Min, orig - step));
            double mseMinus = mseFn();

            if (msePlus < mseCur && msePlus <= mseMinus)
            {
                double best = orig + step, bestMse = msePlus;
                for (int k = 0; k < 30; k++)
                {
                    double next = best + step;
                    if (next > p.Max) break;
                    p.SetValueSilently(next);
                    double m = mseFn();
                    if (m < bestMse) { bestMse = m; best = next; }
                    else break;
                }

                p.SetValueSilently(best);
                return bestMse;
            }

            if (mseMinus < mseCur)
            {
                double best = orig - step, bestMse = mseMinus;
                for (int k = 0; k < 30; k++)
                {
                    double next = best - step;
                    if (next < p.Min) break;
                    p.SetValueSilently(next);
                    double m = mseFn();
                    if (m < bestMse) { bestMse = m; best = next; }
                    else break;
                }

                p.SetValueSilently(best);
                return bestMse;
            }

            p.SetValueSilently(orig);
        }

        p.SetValueSilently(orig);
        return mseCur;
    }

    private IEnumerable<Parameter> AllParameters()
    {
        foreach (var p in BackgroundParameters()) yield return p;
        foreach (var p in OscillatorParameters()) yield return p;
    }

    public (double[] eps1, double[] eps2) ComputeEps(IMaterialModel material)
    {
        var (n, k, _) = material.CalculateOpticalConstants(_wavelengths);
        var eps1 = new double[_wavelengths.Length];
        var eps2 = new double[_wavelengths.Length];
        for (int i = 0; i < _wavelengths.Length; i++)
        {
            eps1[i] = n[i] * n[i] - k[i] * k[i];
            eps2[i] = 2.0 * n[i] * k[i];
        }

        return (eps1, eps2);
    }

    public (double[] eps1, double[] eps2) ReferenceEps() =>
        _reference != null ? ComputeEps(_reference) : (Array.Empty<double>(), Array.Empty<double>());

    public bool HasReference => _reference != null;

    /// <summary>True when the selected oscillator was shift-click dropped (manual amplitude control).</summary>
    public bool IsSelectedManualAmplitude =>
        SelectedOscillator != null && _manualAmplitudeOscillators.Contains(SelectedOscillator.Osc);

    // ---- Handle helpers --------------------------------------------------

    /// <summary>Peak energy (eV) of the selected oscillator, if it has one.</summary>
    public double? SelectedEnEv => SelectedOscillator?.Osc switch
    {
        TaucLorentzOscillator tl => tl.En.Value,
        GaussianOscillator ga => ga.En.Value,
        LorentzOscillator lo => lo.En.Value,
        _ => null, // Drude has no resonance energy
    };

    /// <summary>Broadening (eV) of the selected oscillator, if it has one.</summary>
    public double? SelectedBrEv => SelectedOscillator?.Osc switch
    {
        TaucLorentzOscillator tl => tl.Br.Value,
        GaussianOscillator ga => ga.Br.Value,
        LorentzOscillator lo => lo.Br.Value,
        _ => null,
    };

    /// <summary>Wavelength (nm) the Drude control-point handle sits at; 0 = default to the longest measured
    /// wavelength. Tracks the last drag so the handle stays under the pointer rather than snapping back.</summary>
    private double _drudeHandleWl;

    /// <summary>Working-model eps2 at the given wavelength (nm), via nearest-sample lookup.</summary>
    public double Eps2At(double wavelengthNm)
    {
        var (_, e2) = ComputeEps(Working);
        if (e2.Length == 0) return 0;
        int best = NearestWavelengthIndex(wavelengthNm);
        return best >= 0 ? e2[best] : 0;
    }

    /// <summary>
    /// Handle positions for the selected oscillator on the eps-2 plot. Gaussians use analytic FWHM
    /// (En ± Br/2) with both width handles at Amp/2 so the connecting line stays horizontal.
    /// </summary>
    public bool TryGetFwhmHandleData(
        out double peakWl, out double peakEps2,
        out double leftWl, out double leftEps2,
        out double rightWl, out double rightEps2)
    {
        peakWl = peakEps2 = leftWl = leftEps2 = rightWl = rightEps2 = 0;

        return SelectedOscillator?.Osc switch
        {
            GaussianOscillator ga => TryGetGaussianHandleData(ga, out peakWl, out peakEps2,
                out leftWl, out leftEps2, out rightWl, out rightEps2),
            // Tauc-Lorentz is asymmetric (bandgap cutoff), so its true peak and half-maxima are not
            // at En / En +- Br/2 - scan the oscillator's own eps-2 to place the handles on the curve.
            TaucLorentzOscillator tl => TryGetOscillatorScannedHandleData(tl, out peakWl, out peakEps2,
                out leftWl, out leftEps2, out rightWl, out rightEps2),
            // Lorentz is a symmetric peak like a Gaussian but its eps2 peak height is not Amp, so scan
            // its own curve for the peak + half-maxima (same rule the Tauc-Lorentz uses).
            LorentzOscillator lo => TryGetOscillatorScannedHandleData(lo, out peakWl, out peakEps2,
                out leftWl, out leftEps2, out rightWl, out rightEps2),
            // Drude has no peak: a single handle on the curve scales Ep (no symmetric width handles).
            DrudeOscillator dr => TryGetDrudeHandleData(dr, out peakWl, out peakEps2,
                out leftWl, out leftEps2, out rightWl, out rightEps2),
            _ => TryGetScannedHandleData(out peakWl, out peakEps2, out leftWl, out leftEps2, out rightWl, out rightEps2),
        };
    }

    /// <summary>
    /// Peak and half-maximum handle positions taken directly from a single oscillator's own eps-2
    /// curve (scanned in energy). Correct for asymmetric lineshapes such as Tauc-Lorentz, where the
    /// peak is not at En and the FWHM points are not at En +- Br/2.
    /// </summary>
    private static bool TryGetOscillatorScannedHandleData(OscillatorBase osc,
        out double peakWl, out double peakEps2,
        out double leftWl, out double leftEps2,
        out double rightWl, out double rightEps2)
    {
        peakWl = peakEps2 = leftWl = leftEps2 = rightWl = rightEps2 = 0;

        double en, br, eg;
        switch (osc)
        {
            case TaucLorentzOscillator tl:
                en = tl.En.Value; br = Math.Max(tl.Br.Value, 1e-9); eg = Math.Max(0, tl.Eg.Value);
                break;
            case LorentzOscillator lo:
                en = lo.En.Value; br = Math.Max(lo.Br.Value, 1e-9); eg = 0.0;
                break;
            default:
                return false;
        }

        if (en <= 0) return false;

        // Scan from just above the bandgap up past the resonance and its high-energy tail.
        double eLo = Math.Max(eg + 1e-3, 0.05);
        double eHi = Math.Max(Math.Max(en, eg) + 8.0 * br, en * 1.5) + 1.0;
        if (eHi <= eLo) return false;

        const int N = 4000;
        double step = (eHi - eLo) / (N - 1);
        var es = new double[N];
        var vs = new double[N];
        int peakIdx = 0;
        double peakV = 0;
        for (int i = 0; i < N; i++)
        {
            double e = eLo + i * step;
            es[i] = e;
            double v = osc.EvaluateEpsilon(e).de2;
            if (!double.IsFinite(v) || v < 0) v = 0;
            vs[i] = v;
            if (v > peakV) { peakV = v; peakIdx = i; }
        }

        if (peakV <= 0) return false;

        peakWl = 1240.0 / es[peakIdx];
        peakEps2 = peakV;

        double half = peakV * 0.5;
        double loE = HalfMaxCrossing(es, vs, peakIdx, half, -1);  // toward the bandgap (longer wl)
        double hiE = HalfMaxCrossing(es, vs, peakIdx, half, +1);  // high-energy tail (shorter wl)

        if (loE > 0) { leftWl = 1240.0 / loE; leftEps2 = half; }
        if (hiE > 0) { rightWl = 1240.0 / hiE; rightEps2 = half; }

        return peakWl > 0;
    }

    /// <summary>
    /// Single placement handle for a Drude term (which has no resonance peak): a control point on its
    /// eps-2 curve at the longest measured wavelength (where free-carrier absorption is largest on-screen).
    /// Dragging it scales Ep so the curve passes through the handle (no symmetric width handles).
    /// </summary>
    private bool TryGetDrudeHandleData(DrudeOscillator dr,
        out double peakWl, out double peakEps2,
        out double leftWl, out double leftEps2,
        out double rightWl, out double rightEps2)
    {
        peakWl = peakEps2 = leftWl = leftEps2 = rightWl = rightEps2 = 0;
        if (_wavelengths.Length == 0) return false;
        double maxWl = _wavelengths.Max();
        if (maxWl <= 0) return false;

        // Park the handle where it was last dragged (so it tracks the pointer), else the longest wavelength.
        double wl = _drudeHandleWl > 0 ? Clamp(_drudeHandleWl, _wavelengths.Min(), maxWl) : maxWl;
        double e = 1240.0 / wl;
        double v = dr.EvaluateEpsilon(e).de2;
        if (!double.IsFinite(v) || v <= 0) return false;
        peakWl = wl;
        peakEps2 = v;
        return true; // leftWl/rightWl stay 0 => hasWidth=false (no FWHM handles)
    }

    /// <summary>
    /// Resting position of the Drude SHAPE (broadening) knob: a control point on the eps-2 curve at the
    /// SHORTEST measured wavelength (highest energy), distinct from the amplitude knob (longest wl).
    /// Returns false if there is no Drude selected / no usable point.
    /// </summary>
    public bool TryGetDrudeShapeHandleData(out double wavelengthNm, out double eps2)
    {
        wavelengthNm = 0; eps2 = 0;
        if (SelectedOscillator?.Osc is not DrudeOscillator dr) return false;
        if (_wavelengths.Length == 0) return false;
        double minWl = _wavelengths.Min();
        if (minWl <= 0) return false;
        double e = 1240.0 / minWl;
        double v = dr.EvaluateEpsilon(e).de2;
        if (!double.IsFinite(v) || v <= 0) return false;
        wavelengthNm = minWl;
        eps2 = v;
        return true;
    }

    /// <summary>
    /// Drude SHAPE knob: at fixed energy E_b = 1240/wavelengthNm with the CURRENT Ep, solve the Drude
    /// eps2 expression de2(E_b)=eps2 for the broadening Br (eV), then set it. Ep (amplitude) is left to the
    /// peak/amplitude knob. The quadratic is (eps2·E_b)·Br² − Ep²·Br + (eps2·E_b³) = 0.
    /// </summary>
    public void SetSelectedDrudeShapeFromPlot(double wavelengthNm, double eps2)
    {
        if (SelectedOscillator?.Osc is not DrudeOscillator dr) return;
        if (wavelengthNm <= 0 || eps2 <= 0) return;

        double eb = 1240.0 / wavelengthNm;
        double ep2 = dr.Ep.Value * dr.Ep.Value;
        if (ep2 <= 0 || eb <= 0) return;

        double egCurrent = dr.Br.Value;

        // disc = Ep⁴ − 4·eps2²·E_b⁴. Negative => target above the max achievable eps2 = Ep²/(2·E_b²);
        // clamp Eγ to E_b (the energy that maximises eps2 at fixed Ep).
        double disc = ep2 * ep2 - 4.0 * eps2 * eps2 * eb * eb * eb * eb;
        double egNew;
        if (disc < 0)
        {
            egNew = eb;
        }
        else
        {
            double sq = Math.Sqrt(disc);
            double denom = 2.0 * eps2 * eb;
            double r1 = (ep2 + sq) / denom;
            double r2 = (ep2 - sq) / denom;
            // Pick the root nearest the current Eγ so dragging is continuous.
            egNew = Math.Abs(r1 - egCurrent) <= Math.Abs(r2 - egCurrent) ? r1 : r2;
        }

        if (!(egNew > 0) || !double.IsFinite(egNew)) return;
        dr.Br.Value = Clamp(egNew, dr.Br.Min, dr.Br.Max);

        foreach (var p in SelectedOscillator.Params) p.Refresh();
        RaiseChanged();
    }

    /// <summary>Peak eps-2 of a UNIT-amplitude (Amp=1) Lorentz oscillator with the given En, Br - scanned,
    /// because the Lorentz peak height is Amp/(Br·En) not Amp (so the peak handle must convert through this).</summary>
    private static double LorentzUnitPeakEps2(double en, double br)
    {
        br = Math.Max(br, 1e-9);
        double lo = Math.Max(0.02, en - 6.0 * br);
        double hi = en + 6.0 * br + 0.5;
        if (hi <= lo) return 0;
        const int N = 2000;
        double step = (hi - lo) / (N - 1);
        double best = 0;
        for (int i = 0; i < N; i++)
        {
            double e = lo + i * step;
            double diff = en * en - e * e;
            double d = diff * diff + br * br * e * e;
            if (d > 1e-30) { double val = br * e / d; if (val > best) best = val; }
        }
        return best * en * en;   // FS convention: Amp is scaled by En² in the formula
    }

    /// <summary>Linearly-interpolated half-maximum crossing energy from a peak index, in direction dir (+/-1).</summary>
    private static double HalfMaxCrossing(double[] es, double[] vs, int peakIdx, double half, int dir)
    {
        int i = peakIdx;
        while (i + dir >= 0 && i + dir < vs.Length && vs[i] > half) i += dir;
        if (vs[i] > half) return -1; // never dropped to half within the scan range

        int j = i - dir; // last point still above half
        if (j < 0 || j >= vs.Length) return es[i];

        double v1 = vs[j], v2 = vs[i];
        if (Math.Abs(v1 - v2) < 1e-12) return es[i];
        double t = (v1 - half) / (v1 - v2);
        return es[j] + t * (es[i] - es[j]);
    }

    /// <summary>Wavelength (nm) of the selected Tauc-Lorentz oscillator's bandgap Eg, or null.</summary>
    public double? SelectedEgWavelengthNm =>
        SelectedOscillator?.Osc is TaucLorentzOscillator tl && tl.Eg.Value > 0
            ? 1240.0 / tl.Eg.Value
            : (double?)null;

    /// <summary>
    /// Sets the selected Tauc-Lorentz oscillator's bandgap from a wavelength on the plot. Moving Eg
    /// only changes the lineshape asymmetry: the peak eps2 height is held constant by rescaling Amp.
    /// </summary>
    public void SetSelectedEgFromWavelength(double wavelengthNm)
    {
        if (wavelengthNm <= 0 || SelectedOscillator?.Osc is not TaucLorentzOscillator tl) return;

        double e0 = tl.En.Value;
        double c = tl.Br.Value;
        double egOld = tl.Eg.Value;

        // The gap follows the pointer exactly. A tiny numerical epsilon keeps Eg strictly below E0 (normal
        // model) without a visible clamp.
        double eps = 1e-6 * Math.Max(1.0, e0);
        double egNew = Clamp(1240.0 / wavelengthNm, tl.Eg.Min, Math.Min(tl.Eg.Max, e0 - eps));

        // Tipping / kick-up. Broadening is held FIXED (the reference tool keeps it pinned); the AMPLITUDE
        // carries the change. As the gap nears the resonance the peak must grow, not collapse: drive the
        // peak height as (E0-Eg)_old / (E0-Eg)_new raised to TippingExponent. That exponent (0.59) is
        // calibrated to the reference forward model — moving Eg 3.151 -> 3.20 at C=0.475 reproduces its
        // peak (~56.5) and amplitude (~7630) to within ~1%. The rule telescopes across incremental drags
        // and is exactly reversible when the gap retreats.
        double gapOld = e0 - egOld;
        double gapNew = e0 - egNew;
        if (gapOld > 1e-9 && gapNew > 1e-9)
        {
            double oldPeak = tl.Amp.Value * TaucLorentzUnitPeakEps2(e0, c, egOld);
            double newPeak = oldPeak * Math.Pow(gapOld / gapNew, TippingExponent);
            double unitNew = TaucLorentzUnitPeakEps2(e0, c, egNew);
            if (oldPeak > 0 && unitNew > 1e-9)
                tl.Amp.Value = Clamp(newPeak / unitNew, tl.Amp.Min, tl.Amp.Max);
        }

        tl.Eg.Value = egNew;

        foreach (var p in SelectedOscillator.Params) p.Refresh();
        RaiseChanged();
    }

    /// <summary>
    /// Amp parameter that makes a Tauc-Lorentz oscillator's eps2 peak equal <paramref name="targetPeakEps2"/>.
    /// eps2 is linear in Amp, so Amp = target / (unit-amplitude peak) for the current En/Br/Eg.
    /// </summary>
    private static double AmpForTaucLorentzPeak(TaucLorentzOscillator tl, double targetPeakEps2)
    {
        double unit = TaucLorentzUnitPeakEps2(tl.En.Value, tl.Br.Value, tl.Eg.Value);
        return unit > 1e-9 ? targetPeakEps2 / unit : targetPeakEps2;
    }

    /// <summary>Peak eps2 of a unit-amplitude (Amp=1) Tauc-Lorentz oscillator with the given En/Br/Eg.</summary>
    private static double TaucLorentzUnitPeakEps2(double en, double br, double eg)
    {
        if (en <= 0) return 0;
        br = Math.Max(br, 1e-9);
        eg = Math.Max(0, eg);

        double eLo = Math.Max(eg + 1e-3, 0.05);
        double eHi = Math.Max(Math.Max(en, eg) + 8.0 * br, en * 1.5) + 1.0;
        if (eHi <= eLo) return 0;

        const int N = 2000;
        double step = (eHi - eLo) / (N - 1);
        double peak = 0;
        for (int i = 0; i < N; i++)
        {
            double v = TaucLorentzModel.CalculateEps2(eLo + i * step, eg, en, br, 1.0);
            if (double.IsFinite(v) && v > peak) peak = v;
        }

        return peak;
    }

    private static bool TryGetGaussianHandleData(GaussianOscillator ga,
        out double peakWl, out double peakEps2,
        out double leftWl, out double leftEps2,
        out double rightWl, out double rightEps2)
        => TryGetAnalyticHandleData(ga.En.Value, ga.Br.Value, ga.Amp.Value,
            out peakWl, out peakEps2, out leftWl, out leftEps2, out rightWl, out rightEps2);

    /// <summary>Peak at (En, Amp); width handles at En ± Br/2 both at Amp/2 (horizontal FWHM).</summary>
    private static bool TryGetAnalyticHandleData(double en, double br, double amp,
        out double peakWl, out double peakEps2,
        out double leftWl, out double leftEps2,
        out double rightWl, out double rightEps2)
    {
        peakWl = peakEps2 = leftWl = leftEps2 = rightWl = rightEps2 = 0;
        if (en <= 0) return false;

        br = Math.Max(br, 1e-12);
        amp = Math.Max(amp, 0);

        peakWl = 1240.0 / en;
        peakEps2 = amp;
        double halfAmp = amp * 0.5;
        leftEps2 = rightEps2 = halfAmp;

        leftWl = en > br * 0.5 ? 1240.0 / (en - br * 0.5) : 0;
        rightWl = 1240.0 / (en + br * 0.5);

        return peakWl > 0 && leftWl > 0 && rightWl > 0;
    }

    private bool TryGetScannedHandleData(
        out double peakWl, out double peakEps2,
        out double leftWl, out double leftEps2,
        out double rightWl, out double rightEps2)
    {
        peakWl = peakEps2 = leftWl = leftEps2 = rightWl = rightEps2 = 0;

        if (SelectedEnEv is not double en || en <= 0) return false;

        var (_, e2) = ComputeEps(Working);
        if (_wavelengths.Length == 0 || e2.Length != _wavelengths.Length) return false;

        int peakIdx = NearestWavelengthIndex(1240.0 / en);
        if (peakIdx < 0) return false;

        peakWl = _wavelengths[peakIdx];
        peakEps2 = e2[peakIdx];
        if (peakEps2 <= 0) return true;

        double half = peakEps2 * 0.5;

        int leftIdx = peakIdx;
        while (leftIdx > 0 && e2[leftIdx] > half) leftIdx--;

        int rightIdx = peakIdx;
        while (rightIdx < e2.Length - 1 && e2[rightIdx] > half) rightIdx++;

        if (SelectedBrEv is double br && br > 0)
        {
            if (leftIdx == peakIdx && en > br * 0.5)
            {
                leftWl = 1240.0 / (en - br * 0.5);
                leftEps2 = half;
            }
            else if (leftIdx != peakIdx)
            {
                leftWl = _wavelengths[leftIdx];
                leftEps2 = half;
            }

            if (rightIdx == peakIdx)
            {
                rightWl = 1240.0 / (en + br * 0.5);
                rightEps2 = half;
            }
            else if (rightIdx != peakIdx)
            {
                rightWl = _wavelengths[rightIdx];
                rightEps2 = half;
            }
        }

        return true;
    }

    /// <summary>Sets the selected oscillator's broadening from a wavelength on the plot (FWHM half-width).</summary>
    public void SetSelectedWidthFromWavelength(double wavelengthNm)
    {
        if (SelectedOscillator == null || wavelengthNm <= 0 || SelectedEnEv is not double en) return;

        double energy = 1240.0 / wavelengthNm;
        // Handles sit at En ± Br/2, so Br = 2 × |En − E(handle)|.
        double br = 2.0 * Math.Abs(en - energy);

        switch (SelectedOscillator.Osc)
        {
            case TaucLorentzOscillator tl:
            {
                // Changing only the broadening must pivot around the peak, not rescale it: a Tauc-Lorentz
                // Amp is NOT the peak eps2 (the lineshape height depends on Br/Eg too), so hold the peak
                // height constant by rescaling Amp - exactly as the Eg handle does. Without this, dragging
                // the width handle visibly moves the peak up/down, which it must not.
                double brNew = Clamp(br, tl.Br.Min, tl.Br.Max);
                double unitOld = TaucLorentzUnitPeakEps2(tl.En.Value, tl.Br.Value, tl.Eg.Value);
                double peakHeight = tl.Amp.Value * unitOld;
                tl.Br.Value = brNew;
                double unitNew = TaucLorentzUnitPeakEps2(tl.En.Value, brNew, tl.Eg.Value);
                if (unitNew > 1e-9 && peakHeight > 0)
                    tl.Amp.Value = Clamp(peakHeight / unitNew, tl.Amp.Min, tl.Amp.Max);
                break;
            }
            case GaussianOscillator ga:
                ga.Br.Value = Clamp(br, ga.Br.Min, ga.Br.Max);   // Gaussian Amp already IS the peak eps2
                break;
            case LorentzOscillator lo:
            {
                // Like Tauc-Lorentz: changing width must pivot around the peak, so rescale Amp to hold the
                // peak height constant (Lorentz peak ∝ Amp/Br moves otherwise).
                double brNew = Clamp(br, lo.Br.Min, lo.Br.Max);
                double unitOld = LorentzUnitPeakEps2(lo.En.Value, lo.Br.Value);
                double peakHeight = lo.Amp.Value * unitOld;
                lo.Br.Value = brNew;
                double unitNew = LorentzUnitPeakEps2(lo.En.Value, brNew);
                if (unitNew > 1e-12 && peakHeight > 0)
                    lo.Amp.Value = Clamp(peakHeight / unitNew, lo.Amp.Min, lo.Amp.Max);
                break;
            }
            default:
                return;
        }

        foreach (var p in SelectedOscillator.Params) p.Refresh();
        RaiseChanged();
    }

    public double ComputeMseVsReference()
    {
        if (_reference == null) return double.NaN;
        var (r1, r2) = ComputeEps(_reference);
        var (w1, w2) = ComputeEps(Working);
        double sum = ComputeMseSum(w1, w2, r1, r2, FitTarget);
        if (!double.IsFinite(sum) || sum < 0) return double.NaN;

        int n = Math.Min(w1.Length, w2.Length);
        int terms = 0;
        for (int i = 0; i < n; i++)
        {
            if (!InFitWindow(i)) continue;
            if (FitTarget != DispersionFitTarget.Eps2Only) terms++;
            if (FitTarget != DispersionFitTarget.Eps1Only) terms++;
        }

        return terms > 0 ? Math.Sqrt(sum / terms) : double.NaN;
    }

    private static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

    private int NearestWavelengthIndex(double wavelengthNm)
    {
        if (_wavelengths.Length == 0) return -1;
        int best = 0;
        double bestDiff = Math.Abs(_wavelengths[0] - wavelengthNm);
        for (int i = 1; i < _wavelengths.Length; i++)
        {
            double d = Math.Abs(_wavelengths[i] - wavelengthNm);
            if (d < bestDiff) { bestDiff = d; best = i; }
        }

        return best;
    }

    private void RaiseChanged()
    {
        if (HasReference)
        {
            double mse = ComputeMseVsReference();
            MseText = double.IsNaN(mse) ? "RMSE vs reference: -" : $"RMSE vs reference: {mse:G4}";
        }
        else
        {
            MseText = "No reference dispersion";
        }

        Changed?.Invoke();
    }
}
