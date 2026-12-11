using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Drives the Analysis panel: the layer stack (build/add/remove/replace), parameter editing,
/// LED/roughness toggles, generate, and fit. Backed by the shared <see cref="AnalysisSession"/>.
/// </summary>
public sealed partial class LayerStackViewModel : ObservableObject
{
    private readonly AnalysisSession _session = AppServices.Analysis;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _generateTimer;
    private readonly DispatcherQueueTimer _fitCancelTimer;
    private bool _rebuilding;

    // Stack position (index into Model.Layers) of the selected layer, preserved across sample
    // switches (each sample has its own Model with different layer object references).
    private int _lastSelectedLayerIndex = -1;

    [ObservableProperty]
    private LayerRowViewModel? _selectedRow;

    [ObservableProperty]
    private string _fitStatus = "No fit run yet.";

    [ObservableProperty]
    private bool _isBusy;

    public ObservableCollection<LayerRowViewModel> Rows { get; } = new();

    /// <summary>The top roughness layer, shown in the ambient slot above the stack instead of as a
    /// list row. Null when roughness is off, or when a (legacy) model has the roughness layer
    /// somewhere other than the top — it then stays an ordinary row in <see cref="Rows"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRoughnessSelected))]
    private LayerRowViewModel? _roughnessRow;

    /// <summary>Every displayed row: the ambient-slot roughness (if any) followed by the list rows.</summary>
    private IEnumerable<LayerRowViewModel> AllRows =>
        RoughnessRow == null ? Rows : Rows.Prepend(RoughnessRow);

    private LayerRowViewModel? FindRow(LayerModel? layer) =>
        layer == null ? null : AllRows.FirstOrDefault(r => ReferenceEquals(r.Layer, layer));

    public bool IsRoughnessSelected => RoughnessRow != null && ReferenceEquals(SelectedRow, RoughnessRow);

    /// <summary>Selects the roughness layer (clicking the ambient slot).</summary>
    public void SelectRoughness()
    {
        if (RoughnessRow != null) SelectedRow = RoughnessRow;
    }

    public LayerStackViewModel()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _generateTimer = _dispatcher.CreateTimer();
        _generateTimer.Interval = TimeSpan.FromMilliseconds(220);
        _generateTimer.IsRepeating = false;
        _generateTimer.Tick += async (_, _) => await _session.GenerateAsync();

        // Ctrl+F runs the same Fit as the button (no-op while a fit is already running).
        AppShortcuts.FitRequested = () => { if (FitCommand.CanExecute(null)) FitCommand.Execute(null); };
        // Esc cancels the running fit (and is left to whatever else uses it when none runs).
        AppShortcuts.CancelFitRequested = CancelFitByKey;
        // The Fit button offers Cancel once a fit has run for half a second: a quick fit doesn't flash it, and the second
        // click of a double-click on Fit doesn't cancel the fit the first one started.
        _fitCancelTimer = _dispatcher.CreateTimer();
        _fitCancelTimer.Interval = TimeSpan.FromMilliseconds(500);
        _fitCancelTimer.IsRepeating = false;
        _fitCancelTimer.Tick += (_, _) => IsFitCancellable = _session.CanCancelFit || IsElementFitting;
        AppShortcuts.OpenModelRequested = OpenModel;

        _session.ModelChanged += (_, _) => RunOnUi(Rebuild);
        _session.NewModelLoaded += (_, _) => RunOnUi(ResetWavelengthShiftShown);
        _session.MeasuredChanged += (_, _) => RunOnUi(() =>
        {
            // Opening data sets the LED-bandwidth default from the data kind (FS on, spectroscopic off).
            OnPropertyChanged(nameof(LedCorrection));
            // And the modeling (a Mueller matrix measurement: Mueller matrix modeling) and the geometry (a
            // straight-through one is modeled in transmission, through the substrate).
            OnPropertyChanged(nameof(MuellerModeling));
            OnPropertyChanged(nameof(StandardModeling));
            OnPropertyChanged(nameof(BacksideReflection));
            OnPropertyChanged(nameof(TransmissionEllipsometry));
            OnPropertyChanged(nameof(BacksidePercent));
            OnPropertyChanged(nameof(BacksidePercentFit));
            RefreshBacksideSuppression();
            // The active model changes on a sample switch; keep the toggle + substrate thickness in sync.
            OnPropertyChanged(nameof(EnableIntensityFit));
            OnPropertyChanged(nameof(ShowIntensityFitWeight));
            // Per-sample MSA values/designations belong to the now-active sample's model.
            OnPropertyChanged(nameof(AngleOffset));
            OnPropertyChanged(nameof(FitAngleOffset));
            OnPropertyChanged(nameof(AngleOffsetIsMSA));
            RefreshWavelengthShift();   // and its chips: the wavelengths of the now-active data
            OnPropertyChanged(nameof(NonUniformityPercent));
            OnPropertyChanged(nameof(NonUniformityFit));
            OnPropertyChanged(nameof(NonUniformityIsMSA));
            OnPropertyChanged(nameof(DeltaOffsetEnabled));
            OnPropertyChanged(nameof(DeltaOffset1));
            OnPropertyChanged(nameof(DeltaOffset1Fit));
            OnPropertyChanged(nameof(DeltaOffset1IsMSA));
            OnPropertyChanged(nameof(DeltaOffset2));
            OnPropertyChanged(nameof(DeltaOffset2Fit));
            OnPropertyChanged(nameof(DeltaOffset2IsMSA));
            foreach (var r in AllRows) r.RefreshThicknessVisibility();
            ScheduleGenerate();
        });
        _session.SamplesChanged += (_, _) => RunOnUi(() =>
        {
            OnPropertyChangedAll();
            OnPropertyChanged(nameof(HasIntensityData));
            OnPropertyChanged(nameof(IntensityFitWeight));
            OnPropertyChanged(nameof(HasTransmissionData));
            OnPropertyChanged(nameof(EnableIntensityFit));
            OnPropertyChanged(nameof(ShowIntensityFitWeight));
            OnPropertyChanged(nameof(ShowMsa));   // MSA toggles appear/disappear with the sample count
            OnPropertyChanged(nameof(AngleOffsetIsMSA));
            OnPropertyChanged(nameof(WavelengthShiftIsMSA));
            OnPropertyChanged(nameof(NonUniformityIsMSA));
            OnPropertyChanged(nameof(DeltaOffset1IsMSA));
            OnPropertyChanged(nameof(DeltaOffset2IsMSA));
            foreach (var r in AllRows) r.RefreshThicknessVisibility();
        });
        _session.ModelingChanged += (_, _) => RunOnUi(() =>
        {
            OnPropertyChanged(nameof(MuellerModeling));
            OnPropertyChanged(nameof(StandardModeling));
        });
        _session.FitCompleted += (_, outcome) => RunOnUi(() =>
            FitStatus = outcome.Succeeded ? $"Fit complete. RMSE = {Services.UnitConverter.Format(outcome.Mse)}" : "Fit failed.");
        // A cancelled fit (Cancel, Esc), whoever started it: the model is where the fit stopped, or as it was when the
        // fit had not improved it yet; the status says which, with its RMSE.
        _session.FitCancelled += (_, outcome) => RunOnUi(() =>
            FitStatus = $"{(outcome.KeptProgress ? AnalysisSession.FitStoppedMessage : AnalysisSession.FitCancelledMessage)} RMSE = {Services.UnitConverter.Format(outcome.Mse)}");
        _session.CanCancelFitChanged += (_, _) => RunOnUi(OnCancellableFitChanged);
        // A long starting-value grid search says how far it is, from the fit's worker (dropped once the fit has ended).
        _session.FitProgress = new Progress<string>(text => RunOnUi(() => { if (_session.IsBusy) FitStatus = text; }));
        // A fit started elsewhere (Auto-Fit, the report's Refit, Auto MSA): Fit waits for it, the status says so, and
        // a run that ends without a result gives the previous status back.
        _session.BusyChanged += (_, _) => RunOnUi(() =>
        {
            FitCommand.NotifyCanExecuteChanged();
            FitOrCancelCommand.NotifyCanExecuteChanged();
            if (IsBusy) return;   // this panel's own run keeps its status
            if (_session.IsBusy) { _statusBeforeBusy = FitStatus; FitStatus = FittingText; }
            else if (FitStatus == FittingText && _statusBeforeBusy != null) FitStatus = _statusBeforeBusy;
        });
        // A new measurement: the last fit's status goes with its data (raised before leaving multi-sample mode, so
        // that note, below, still shows).
        _session.ClearedForNewMeasurement += (_, _) => RunOnUi(() => FitStatus = "No fit run yet.");
        // Other data, or a project without a fit, was opened: the last fit's status goes too.
        _session.LastFitCleared += (_, _) => RunOnUi(() => FitStatus = "No fit run yet.");
        // A retarder or polarizer fit reports its search (Peaks…) here, from its worker: always set on the UI thread.
        _session.ElementFitProgress = new Progress<string>(text => RunOnUi(() => FitStatus = text));
        _session.SharedParametersFixed += (_, n) => RunOnUi(() =>
        {
            OnPropertyChangedAll();   // model-level Fit toggles (angle offset, non-uniformity, ...)
            FitStatus = $"Left multi-sample mode: {n} shared parameter{(n == 1 ? " is" : "s are")} now fixed at the multi-sample values; " +
                        "only the MSA (per-sample) parameters still fit.";
        });

        // A dynamic time-slice change (scrub OR playback) moves the model to that slice's stored fit values
        // silently (no ModelChanged, to avoid rebuild/undo churn). The row displays (thickness, n/k, …) are
        // VM computed properties, so re-raise them here — otherwise the editor shows stale values while the
        // model curve tracks. This is what makes the thickness visibly follow the time slider.
        _session.DynamicSelectionChanged += (_, _) => RunOnUi(() =>
        {
            foreach (var r in AllRows) r.RefreshValues();
        });

        UnitSettings.Current.Changed += (_, _) => RunOnUi(OnPropertyChangedAll);

        Rebuild();
    }

    /// <summary>Options ▸ MSA table: the multi-sample parameters' table under the options (remembered).</summary>
    public bool ShowMsaTable
    {
        get => Services.AnalysisSettings.Current.ShowMsaTable;
        set
        {
            if (Services.AnalysisSettings.Current.ShowMsaTable == value) return;
            Services.AnalysisSettings.Current.ShowMsaTable = value;
            OnPropertyChanged();
        }
    }

    /// <summary>A parameter was changed outside its row (the MSA table): the rows show it, the model regenerates.</summary>
    public void RefreshAfterExternalEdit()
    {
        foreach (var r in AllRows) r.RefreshValues();
        ScheduleGenerate();
    }

    public bool LedCorrection
    {
        get => _session.Model.LedCorrectionEnabled;
        set
        {
            if (_session.Model.LedCorrectionEnabled != value)
            {
                _session.Model.LedCorrectionEnabled = value;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>
    /// Mueller matrix modeling: the sample is computed with the 4×4 model, and a Mueller matrix measurement is fitted
    /// element by element. Off is standard modeling: the fit is to N, C and S (a layer with in-plane anisotropy is
    /// still computed with the 4×4 model). The data set the default when they load (a Mueller matrix measurement: on;
    /// standard data: off); a choice made here stays for data of that kind.
    /// </summary>
    public bool MuellerModeling
    {
        get => _session.Model?.MuellerModeling ?? false;
        set
        {
            if (_session.Model == null || _session.Model.MuellerModeling == value) return;
            if (RefuseWhileBusy())
            {
                _dispatcher.TryEnqueue(RaiseModeling);   // the choice flips back
                return;
            }

            _session.SetMuellerModeling(value);
            RaiseModeling();
            ScheduleGenerate();

            void RaiseModeling()
            {
                OnPropertyChanged(nameof(MuellerModeling));
                OnPropertyChanged(nameof(StandardModeling));
            }
        }
    }

    /// <summary>Standard modeling: <see cref="MuellerModeling"/> off. The two are one choice (two radio buttons: the
    /// one that is cleared writes false here, which is the other's news to tell).</summary>
    public bool StandardModeling
    {
        get => !MuellerModeling;
        set { if (value) MuellerModeling = false; }
    }

    /// <summary>
    /// Adds incoherent reflections from the back surface of the substrate to the forward model
    /// (transparent-substrate handling). Uses the substrate Thickness for absorption attenuation.
    /// </summary>
    public bool BacksideReflection
    {
        get => _session.Model.IncludeBacksideReflection;
        set
        {
            if (_session.Model.IncludeBacksideReflection != value)
            {
                _session.Model.IncludeBacksideReflection = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BacksidePercent));
                OnPropertyChanged(nameof(BacksidePercentFit));
                // Backside reflection uses the substrate bulk thickness (absorption), so show/hide it.
                foreach (var r in AllRows) r.RefreshThicknessVisibility();
                RefreshBacksideSuppression();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>
    /// Backside-reflection option: the ellipsometric data was measured in TRANSMISSION, so the model computes Psi/Delta
    /// of the beam that has passed through the sample (tp/ts) instead of the reflected one. Simulations and fits follow it.
    /// </summary>
    public bool TransmissionEllipsometry
    {
        get => _session.Model.TransmissionEllipsometry;
        set
        {
            if (_session.Model.TransmissionEllipsometry != value)
            {
                _session.Model.TransmissionEllipsometry = value;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>
    /// Non-null when backside reflection is ON but the substrate's absorption over its bulk
    /// thickness suppresses the round trip to (near) nothing - the classic trap: a fitted
    /// "transparent" substrate carrying a small residual k over 1 mm makes the toggle appear
    /// to do nothing, while a fresh Cauchy (k exactly 0) responds visibly.
    /// </summary>
    public string? BacksideSuppressionWarning
    {
        get
        {
            var m = _session.Model;
            if (m is not { IncludeBacksideReflection: true }) return null;
            var sub = m.Layers?.FirstOrDefault(l => l.IsSubstrate);
            if (sub?.Material == null || sub.Thickness == null) return null;

            try
            {
                const double wl = 600.0;
                var (_, kArr, _) = sub.Material.CalculateOpticalConstants(new[] { wl });
                double k = kArr is { Length: > 0 } ? kArr[0] : 0.0;
                double alpha2 = Math.Exp(-8.0 * Math.PI * Math.Abs(k) * sub.Thickness.Value / wl);
                if (alpha2 < 0.05)
                    return $"Substrate absorption suppresses the backside contribution to ~{alpha2 * 100:0.#}% "
                         + $"(k = {k:0.##E+0} at 600 nm over {sub.Thickness.Value / 1e6:0.###} mm). "
                         + "For a transparent-substrate model, set the substrate k to 0 (or correct its thickness).";
            }
            catch
            {
                // Substrate needs stack context (coupled/EMA) - no warning.
            }

            return null;
        }
    }

    public bool ShowBacksideSuppression => BacksideSuppressionWarning != null;

    private void RefreshBacksideSuppression()
    {
        OnPropertyChanged(nameof(BacksideSuppressionWarning));
        OnPropertyChanged(nameof(ShowBacksideSuppression));
    }

    /// <summary>Percentage (0-100) of backside-reflected light collected by the detector.</summary>
    public double BacksidePercent
    {
        get => _session.Model.BacksidePercent?.Value ?? 100.0;
        set
        {
            if (!double.IsFinite(value)) { OnPropertyChanged(); return; }   // a cleared box: the last value comes back
            var p = _session.Model.BacksidePercent;
            if (p == null) return;
            double v = Math.Max(p.Min, Math.Min(p.Max, value));
            if (p.Value != v)
            {
                p.Value = v;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>Whether the backside collection percentage is optimized during the fit.</summary>
    public bool BacksidePercentFit
    {
        get => _session.Model.BacksidePercent?.Fit ?? false;
        set
        {
            var p = _session.Model.BacksidePercent;
            if (p != null && p.Fit != value)
            {
                p.Fit = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Models thickness non-uniformity across the measurement spot: the forward model averages
    /// incoherently over a 9-point Gaussian distribution of film thicknesses.
    /// </summary>
    public bool NonUniformityEnabled
    {
        get => _session.Model.ThicknessNonUniformityEnabled;
        set
        {
            if (_session.Model.ThicknessNonUniformityEnabled != value)
            {
                _session.Model.ThicknessNonUniformityEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(NonUniformityPercent));
                OnPropertyChanged(nameof(NonUniformityFit));
                ScheduleGenerate();
            }
        }
    }

    /// <summary>Thickness non-uniformity (FWHM, % of nominal thickness).</summary>
    public double NonUniformityPercent
    {
        get => _session.Model.NonUniformityPercent?.Value ?? 0.0;
        set
        {
            if (!double.IsFinite(value)) { OnPropertyChanged(); return; }   // a cleared box: the last value comes back
            var p = _session.Model.NonUniformityPercent;
            if (p == null) return;
            double v = Math.Max(p.Min, Math.Min(p.Max, value));
            if (p.Value != v)
            {
                p.Value = v;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>Whether the non-uniformity percentage is optimized during the fit.</summary>
    public bool NonUniformityFit
    {
        get => _session.Model.NonUniformityPercent?.Fit ?? false;
        set
        {
            var p = _session.Model.NonUniformityPercent;
            if (p != null && p.Fit != value)
            {
                p.Fit = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Multi-sample designation for the non-uniformity percentage: when on, each sample fits its own
    /// non-uniformity value; when off, one value is shared across all samples. Meaningful only with
    /// multiple samples loaded (see <see cref="ShowMsa"/>).
    /// </summary>
    public bool NonUniformityIsMSA
    {
        get => _session.Model.NonUniformityPercent?.IsMSA ?? false;
        set
        {
            var p = _session.Model.NonUniformityPercent;
            if (p != null && p.IsMSA != value)
            {
                p.IsMSA = value;
                OnPropertyChanged();
                ScheduleGenerate();   // GenerateAsync syncs the MSA designation to sibling samples
            }
        }
    }

    /// <summary>
    /// Models the angular spread of the probe beam: the forward model averages incoherently over a
    /// 9-point Gaussian distribution of angles of incidence.
    /// </summary>
    public bool AngleSpreadEnabled
    {
        get => _session.Model.AngleSpreadEnabled;
        set
        {
            if (_session.Model.AngleSpreadEnabled != value)
            {
                _session.Model.AngleSpreadEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AngleSpreadDeg));
                OnPropertyChanged(nameof(AngleSpreadFit));
                ScheduleGenerate();
            }
        }
    }

    /// <summary>Angle spread (FWHM, degrees) of the angle-of-incidence distribution.</summary>
    public double AngleSpreadDeg
    {
        get => _session.Model.AngleSpreadDeg?.Value ?? 0.0;
        set
        {
            if (!double.IsFinite(value)) { OnPropertyChanged(); return; }   // a cleared box: the last value comes back
            var p = _session.Model.AngleSpreadDeg;
            if (p == null) return;
            double v = Math.Max(p.Min, Math.Min(p.Max, value));
            if (p.Value != v)
            {
                p.Value = v;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>Whether the angle spread is optimized during the fit.</summary>
    public bool AngleSpreadFit
    {
        get => _session.Model.AngleSpreadDeg?.Fit ?? false;
        set
        {
            var p = _session.Model.AngleSpreadDeg;
            if (p != null && p.Fit != value)
            {
                p.Fit = value;
                OnPropertyChanged();
            }
        }
    }

    // ---- Delta offset: δΔ(λ) = A·(λref/λ) + B·(λref/λ)² added to the model Delta (degrees) --------

    /// <summary>
    /// When on, a wavelength-dependent offset (two coefficients going as 1/λ and 1/λ²) is added to the
    /// model Delta to correct a systematic retardance error. N is unaffected; only C/S rotate.
    /// </summary>
    public bool DeltaOffsetEnabled
    {
        get => _session.Model.DeltaOffsetEnabled;
        set
        {
            if (_session.Model.DeltaOffsetEnabled != value)
            {
                _session.Model.DeltaOffsetEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DeltaOffset1));
                OnPropertyChanged(nameof(DeltaOffset1Fit));
                OnPropertyChanged(nameof(DeltaOffset2));
                OnPropertyChanged(nameof(DeltaOffset2Fit));
                ScheduleGenerate();
            }
        }
    }

    /// <summary>Delta-offset coefficient A (deg) for the 1/λ term.</summary>
    public double DeltaOffset1
    {
        get => _session.Model.DeltaOffset1?.Value ?? 0.0;
        set
        {
            if (!double.IsFinite(value)) { OnPropertyChanged(); return; }   // a cleared box: the last value comes back
            var p = _session.Model.DeltaOffset1;
            if (p == null) return;
            double v = Math.Max(p.Min, Math.Min(p.Max, value));
            if (p.Value != v) { p.Value = v; OnPropertyChanged(); ScheduleGenerate(); }
        }
    }

    /// <summary>Whether the 1/λ delta-offset coefficient is optimized during the fit.</summary>
    public bool DeltaOffset1Fit
    {
        get => _session.Model.DeltaOffset1?.Fit ?? false;
        set { var p = _session.Model.DeltaOffset1; if (p != null && p.Fit != value) { p.Fit = value; OnPropertyChanged(); } }
    }

    /// <summary>Multi-sample designation for the 1/λ delta-offset coefficient.</summary>
    public bool DeltaOffset1IsMSA
    {
        get => _session.Model.DeltaOffset1?.IsMSA ?? false;
        set { var p = _session.Model.DeltaOffset1; if (p != null && p.IsMSA != value) { p.IsMSA = value; OnPropertyChanged(); ScheduleGenerate(); } }
    }

    /// <summary>Delta-offset coefficient B (deg) for the 1/λ² term.</summary>
    public double DeltaOffset2
    {
        get => _session.Model.DeltaOffset2?.Value ?? 0.0;
        set
        {
            if (!double.IsFinite(value)) { OnPropertyChanged(); return; }   // a cleared box: the last value comes back
            var p = _session.Model.DeltaOffset2;
            if (p == null) return;
            double v = Math.Max(p.Min, Math.Min(p.Max, value));
            if (p.Value != v) { p.Value = v; OnPropertyChanged(); ScheduleGenerate(); }
        }
    }

    /// <summary>Whether the 1/λ² delta-offset coefficient is optimized during the fit.</summary>
    public bool DeltaOffset2Fit
    {
        get => _session.Model.DeltaOffset2?.Fit ?? false;
        set { var p = _session.Model.DeltaOffset2; if (p != null && p.Fit != value) { p.Fit = value; OnPropertyChanged(); } }
    }

    /// <summary>Multi-sample designation for the 1/λ² delta-offset coefficient.</summary>
    public bool DeltaOffset2IsMSA
    {
        get => _session.Model.DeltaOffset2?.IsMSA ?? false;
        set { var p = _session.Model.DeltaOffset2; if (p != null && p.IsMSA != value) { p.IsMSA = value; OnPropertyChanged(); ScheduleGenerate(); } }
    }

    /// <summary>
    /// When on, the fit uses depolarization as a fourth channel (N, C, S, depolarization). The
    /// model depolarization comes from depolarizing features such as thickness non-uniformity, so
    /// this is what lets the fit actually constrain them.
    /// </summary>
    public bool IncludeDepolarization
    {
        get => _session.Model.IncludeDepolarization;
        set
        {
            if (_session.Model.IncludeDepolarization != value)
            {
                _session.Model.IncludeDepolarization = value;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    public bool RoughnessEnabled
    {
        get => _session.Model.RoughnessEnabled;
        set
        {
            if (_session.Model.RoughnessEnabled == value) return;
            if (RefuseWhileBusy())
            {
                _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(RoughnessEnabled)));   // the switch flips back
                return;
            }

            var before = CaptureStack(_session.Model);   // the roughness layer moves the backside films' combined index
            if (value) LayerFactory.AddRoughness(_session.Model);
            else LayerFactory.RemoveRoughness(_session.Model);
            FollowStructureChange(before, _session.Model);

            OnPropertyChanged();
            _session.NotifyModelChanged();
            ScheduleGenerate();
        }
    }

    public bool HasSubstrate => _session.Model.Layers.Any(l => l.IsSubstrate);

    /// <summary>True when at least one intensity (reflectance OR transmittance) dataset is loaded.</summary>
    public bool HasIntensityData =>
        _session.Store.Samples.Any(s => s.DataType is Data.SampleDataType.Reflection or Data.SampleDataType.Transmission);

    /// <summary>
    /// Relative fit weight (percent) applied to intensity (reflectance/transmittance) datasets in the
    /// combined fit, so they can be balanced against the much smaller ellipsometry wavelength count.
    /// Applies to both reflection and transmission samples.
    /// </summary>
    public double IntensityFitWeight
    {
        get
        {
            var s = _session.Store.Samples.FirstOrDefault(x => x.IsIntensity);
            return s?.FitWeightPercent ?? 100.0;
        }
        set
        {
            if (double.IsFinite(value))   // a cleared box: the last value comes back (below)
                foreach (var s in _session.Store.Samples)
                    if (s.IsIntensity) s.FitWeightPercent = value;
            OnPropertyChanged();
        }
    }

    /// <summary>True when at least one transmission (T) dataset has been appended.</summary>
    public bool HasTransmissionData =>
        _session.Store.Samples.Any(s => s.DataType == Data.SampleDataType.Transmission);

    /// <summary>
    /// When on, appended intensity datasets — reflectance (R) AND transmittance (T) — participate in the
    /// combined fit. When off, intensity data is shown for comparison but excluded from the fit.
    /// Auto-enabled when any intensity data is loaded.
    /// </summary>
    public bool EnableIntensityFit
    {
        get => _session.IntensityFitEnabled;
        set
        {
            if (_session.IntensityFitEnabled != value)
            {
                _session.SetIntensityFitEnabled(value); // applied to every sample model (global)
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowIntensityFitWeight));
                ScheduleGenerate();
            }
        }
    }

    /// <summary>The intensity fit weight is only relevant (and shown) when intensity data is loaded AND its fit is enabled.</summary>
    public bool ShowIntensityFitWeight => HasIntensityData && EnableIntensityFit;

    /// <summary>A common offset (deg) added to every measured angle of incidence in the forward model.</summary>
    public double AngleOffset
    {
        get => _session.Model?.AngleOffsetDeg?.Value ?? 0.0;
        set
        {
            if (!double.IsFinite(value)) { OnPropertyChanged(); return; }   // a cleared box: the last value comes back
            if (_session.Model?.AngleOffsetDeg is { } p && p.Value != value)
            {
                p.Value = value;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>When enabled, the fit solves the common angle offset (useful for multi-angle data).</summary>
    public bool FitAngleOffset
    {
        get => _session.Model?.AngleOffsetDeg?.Fit ?? false;
        set { if (_session.Model?.AngleOffsetDeg is { } p && p.Fit != value) { p.Fit = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Multi-sample designation for the angle offset: when on, each sample fits its own angle offset;
    /// when off, one offset is shared across all samples. Meaningful only with multiple samples loaded.
    /// </summary>
    public bool AngleOffsetIsMSA
    {
        get => _session.Model?.AngleOffsetDeg?.IsMSA ?? false;
        set
        {
            if (_session.Model?.AngleOffsetDeg is { } p && p.IsMSA != value)
            {
                p.IsMSA = value;
                OnPropertyChanged();
                ScheduleGenerate();   // GenerateAsync syncs the MSA designation to sibling samples
            }
        }
    }

    // Shown-state for the angle-offset option (it has no model flag: "off" = offset 0, not fitted).
    private bool _angleOffsetShown;

    /// <summary>
    /// Angle-offset option in the Options menu. On whenever the offset is in use (non-zero or fitted)
    /// or the user switched it on; switching it off zeroes the offset and stops fitting it, so an
    /// "off" option never silently shifts the angle.
    /// </summary>
    public bool AngleOffsetEnabled
    {
        get => _angleOffsetShown || AngleOffset != 0.0 || FitAngleOffset;
        set
        {
            _angleOffsetShown = value;
            if (!value)
            {
                FitAngleOffset = false;
                AngleOffset = 0.0;
            }

            OnPropertyChanged();
        }
    }

    // The angle-offset card's visibility derives from the offset value and its Fit flag; the wavelength-shift card's
    // from the shift and its Fit flag.
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(AngleOffset) or nameof(FitAngleOffset))
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(AngleOffsetEnabled)));
        if (e.PropertyName is nameof(WavelengthShift) or nameof(FitWavelengthShift))
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(WavelengthShiftEnabled)));
    }

    /// <summary>MSA (per-sample) designation is only meaningful when multiple samples are loaded.</summary>
    public bool ShowMsa => _session.IsMultiSample;

    /// <summary>
    /// Adds a layer. The first layer added becomes the substrate. Subsequent layers are films
    /// inserted above (toward the ambient) or below the currently selected layer. The new layer
    /// becomes the selection, so repeated adds keep stacking up (or down) from it.
    /// </summary>
    public void AddLayer(IMaterialModel material, string label, bool above = true)
    {
        if (RefuseWhileBusy()) return;
        var model = _session.Model;
        var before = CaptureStack(model);
        LayerModel added;
        if (!model.Layers.Any(l => l.IsSubstrate))
        {
            added = LayerFactory.CreateSubstrate(material, label);
            model.Layers.Insert(0, added);
        }
        else
        {
            int filmCount = model.Layers.Count(l => !l.IsSubstrate);
            var film = LayerFactory.CreateFilm(material, filmCount, label);
            added = film;

            int insertIndex = model.Layers.Count; // default: very top
            if (SelectedRow != null)
            {
                int selIdx = model.Layers.IndexOf(SelectedRow.Layer);
                if (selIdx >= 0)
                {
                    // Layers[0] = substrate (bottom); higher list index = higher in the stack.
                    insertIndex = above ? selIdx + 1 : selIdx;
                }
            }

            // Never insert below the substrate (keep it at the bottom), nor above a top roughness
            // layer (it stays the surface, in the ambient slot).
            int top = model.Layers.Count;
            if (model.Layers[^1].Material is EMAModel { IsRoughness: true } && !model.Layers[^1].IsSubstrate) top--;
            insertIndex = Math.Max(1, Math.Min(insertIndex, top));
            model.Layers.Insert(insertIndex, film);
        }

        // Couplings (and the new layer's own target) follow the layers the insert moved up.
        FollowStructureChange(before, model);
        LayerFactory.RecalculateLayerIndices(model);
        _session.NotifyModelChanged();
        SelectedRow = FindRow(added) ?? SelectedRow;
        ScheduleGenerate();
    }

    /// <summary>Replaces a layer's material, preserving thickness for films.</summary>
    public void ReplaceLayerMaterial(LayerRowViewModel row, IMaterialModel material, string label)
    {
        if (row?.Layer == null || material == null || RefuseWhileBusy()) return;
        // history entry first, so the model as it was (e.g. an AI result) is one pick away in the reset list
        _session.CaptureSnapshot($"Before loading {label}", _session.ComputeCurrentMse());
        // Every sample's copy of the layer takes it too (multi-sample: one structure), each keeping its own thickness.
        _session.SetLayerMaterial(row.Layer, material, LayerFactory.FormatName(row.Layer.IsSubstrate, label));
        // Rebuild the parameter editor from the new material so its rows (and their Fit checkboxes)
        // reflect it - in particular, oscillators that were marked to fit in the Edit-dispersion window
        // stay marked to fit in the analysis screen (the editor's Fit flags live on these parameters).
        row.RebuildParameters();
        SelectedRow = row;
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>A graded layer's host material is replaced (its oscillators were edited in the Oscillator Model
    /// Editor): the gradient, the layer's name and its thickness stay.</summary>
    public void ReplaceGradedHost(LayerRowViewModel row, IMaterialModel host)
    {
        if (row?.Layer?.Material is not GradedModel graded || host == null || RefuseWhileBusy()) return;
        _session.CaptureSnapshot("Before editing the oscillators", _session.ComputeCurrentMse());
        var next = (GradedModel)graded.DeepClone();
        next.Inner = host;
        _session.SetLayerMaterial(row.Layer, next, null);
        row.RebuildParameters();
        SelectedRow = row;
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>Replaces the selected layer's material, preserving thickness for films.</summary>
    public void ReplaceSelectedMaterial(IMaterialModel material, string label)
    {
        if (SelectedRow == null) return;
        ReplaceLayerMaterial(SelectedRow, material, label);
    }

    /// <summary>
    /// Couples a layer's optical constants WHOLESALE to another layer: the material becomes a
    /// <see cref="CoupledModel"/> whose n,k always mirror the target layer's, so the target's dispersion
    /// is fit once and both layers follow — no parameter-by-parameter coupling needed. The target can be
    /// any other layer, above or below, front or backside: <paramref name="targetListIndex"/> is its combined index
    /// (front stack from the substrate up, then the backside films). The forward model computes the target first.
    /// </summary>
    public void CoupleLayerTo(LayerRowViewModel row, int targetListIndex)
    {
        if (row?.Layer is not { } layer || _session.Model is not { } model || RefuseWhileBusy()) return;
        var layers = model.Layers.Concat(model.BacksideLayers).ToList();
        int self = layers.IndexOf(layer);
        if (self < 0 || targetListIndex < 0 || targetListIndex >= layers.Count || targetListIndex == self) return;

        // A coupling inside the model is part of the shared structure: every sample's copy couples to its own target.
        string name = $"Coupled: {layers[targetListIndex].Name}";
        _session.EditLayerInEverySample(layer, l =>
        {
            l.Material = new CoupledModel { TargetLayerIndex = targetListIndex };
            l.Name = name;
        });

        AfterLayerCouplingChanged(layer);
    }

    /// <summary>
    /// Couples a layer's optical constants to ANOTHER SAMPLE's layer (MSA): n,k always mirror the
    /// target sample's layer, so fitting that sample's dispersion drives this layer too. Cross-sample
    /// layer couplings are per-sample designations (the structure sync leaves them alone) and, unlike
    /// within-model coupling, the target can be ANY layer (the target model computes independently).
    /// </summary>
    public void CoupleLayerToSample(LayerRowViewModel row, int targetSampleIndex, int targetListIndex)
    {
        if (row?.Layer is not { } layer || RefuseWhileBusy()) return;
        var samples = _session.Store.Samples;
        if (targetSampleIndex < 0 || targetSampleIndex >= samples.Count) return;
        var targetModel = samples[targetSampleIndex].Model;
        if (targetModel == null || targetListIndex < 0 || targetListIndex >= targetModel.Layers.Count) return;
        if (targetSampleIndex == _session.Store.ActiveSampleIndex) { CoupleLayerTo(row, targetListIndex); return; }

        layer.Material = new CoupledModel
        {
            TargetLayerIndex = targetListIndex,
            TargetSampleIndex = targetSampleIndex,
            TargetModel = targetModel,
        };
        layer.Name = $"Coupled: {samples[targetSampleIndex].Label}: {targetModel.Layers[targetListIndex].Name}";

        AfterLayerCouplingChanged(layer);
    }

    /// <summary>
    /// Renames a layer: the label shown in the stack, the results, plots and saved models. A blank name, or the
    /// same name, changes nothing. The other samples of a multi-sample set take the name at the next fit.
    /// </summary>
    public void RenameLayer(LayerRowViewModel row, string name)
    {
        name = (name ?? "").Trim();
        if (row?.Layer == null || name.Length == 0 || name == row.Name) return;
        row.Name = name;
        _session.NotifyModelChanged();   // everything that shows layer names refreshes
    }

    /// <summary>
    /// Detaches a coupled layer: the <see cref="CoupledModel"/> is replaced by a DEEP COPY of the target
    /// layer's material (own model or the target sample's), so the layer keeps its current optical
    /// constants but becomes independent.
    /// </summary>
    public void DetachCoupledLayer(LayerRowViewModel row)
    {
        if (row?.Layer is not { } layer || layer.Material is not CoupledModel cm || RefuseWhileBusy()) return;

        if (cm.TargetSampleIndex < 0)
        {
            // Coupled inside the model (shared structure): every sample's copy detaches from its own target.
            _session.EditLayerInEverySample(layer, (m, l) =>
            {
                var own = m.Layers.Concat(m.BacksideLayers).ToList();
                if (l.Material is not CoupledModel { TargetSampleIndex: < 0 } c || c.TargetLayerIndex < 0 || c.TargetLayerIndex >= own.Count) return;
                l.Material = own[c.TargetLayerIndex].Material.DeepClone();
                l.Name = own[c.TargetLayerIndex].Name;
            });
            AfterLayerCouplingChanged(layer);
            return;
        }

        // Coupled to another sample: the copy comes from the model the coupling is bound to (it still holds the target's
        // material when that sample has gone), never from this sample's own stack.
        var targetLayers = cm.TargetModel?.Layers;
        if (targetLayers == null || cm.TargetLayerIndex < 0 || cm.TargetLayerIndex >= targetLayers.Count)
        {
            FitStatus = "The coupled sample is no longer loaded: the layer stays as it is.";
            return;
        }

        var target = targetLayers[cm.TargetLayerIndex];
        layer.Material = target.Material.DeepClone();
        layer.Name = target.Name;

        AfterLayerCouplingChanged(layer);
    }

    /// <summary>A material chosen for an FS-1 placeholder layer (missing layer file) ends its red state.</summary>
    private static void ResolvePlaceholder(LayerModel layer)
    {
        if (layer.MissingMaterial == null) return;
        layer.MissingMaterial = null;
        layer.LayerColor = LayerFactory.DefaultColor(layer);
    }

    private void AfterLayerCouplingChanged(LayerModel layer)
    {
        ResolvePlaceholder(layer);
        _session.SyncSharedParametersToAllSamples();   // binds cross-sample layer couplings too
        _session.NotifyModelChanged();
        SelectedRow = FindRow(layer) ?? SelectedRow;
        ScheduleGenerate();
    }

    /// <summary>
    /// "Convert to anisotropic" / "Convert to isotropic": converting wraps the layer's material as the ordinary (XY)
    /// arm of an anisotropic one with a deep-cloned extraordinary (Z) arm: uniaxial, its optic axis along the surface
    /// normal (the layer editor makes it biaxial and turns its axes); converting back restores XY.
    /// </summary>
    public void ToggleAnisotropy(LayerRowViewModel row)
    {
        if (row?.Layer is not { } layer || RefuseWhileBusy()) return;
        bool remove = layer.Material is UniaxialModel;
        if (!remove && !row.CanAddAnisotropy) return;

        _session.EditLayerInEverySample(layer, l =>   // every sample's copy (multi-sample: one structure)
        {
            if (remove && l.Material is UniaxialModel uni)
                l.Material = uni.MaterialXY ?? uni.MaterialZ ?? l.Material;
            else if (!remove && l.Material is not UniaxialModel)
            {
                l.Material = new UniaxialModel(l.Material, l.Material.DeepClone());
            }
        });

        _session.NotifyModelChanged();
        SelectedRow = FindRow(layer) ?? SelectedRow;
        ScheduleGenerate();
    }

    /// <summary>
    /// Toggles an index gradient on a layer: adding wraps the current material as a
    /// <see cref="GradedModel"/> (sliced linear index gradient, controlled by %Inhomogeneity and
    /// slice count); removing restores the host material.
    /// </summary>
    public void ToggleGradient(LayerRowViewModel row)
    {
        if (row?.Layer is not { } layer || RefuseWhileBusy()) return;
        bool remove = layer.Material is GradedModel;
        if (!remove && !row.CanAddGradient) return;

        _session.EditLayerInEverySample(layer, l =>   // every sample's copy (multi-sample: one structure)
        {
            if (remove && l.Material is GradedModel graded)
            {
                l.Material = graded.Inner ?? l.Material;
            }
            else if (!remove && l.Material is not GradedModel)
            {
                // The gradient exists to be fitted: its amplitude starts fit-enabled.
                var graded2 = new GradedModel(l.Material);
                graded2.Inhomogeneity.Fit = true;
                l.Material = graded2;
            }
        });

        _session.NotifyModelChanged();
        SelectedRow = FindRow(layer) ?? SelectedRow;
        ScheduleGenerate();
    }

    /// <summary>
    /// Switches a graded layer between the Linear and Standard (EMA void) grade types, handing
    /// the fit enrollment from the outgoing type's knobs to the incoming type's so the fit picks
    /// up the right parameters immediately.
    /// </summary>
    public void SetGradientType(LayerRowViewModel row, GradeType type)
    {
        if (row?.Layer.Material is not GradedModel g0 || g0.Type == type || RefuseWhileBusy()) return;

        _session.EditLayerInEverySample(row.Layer, l =>   // every sample's copy (multi-sample: one structure)
        {
            if (l.Material is not GradedModel g || g.Type == type) return;
            g.Type = type;
            if (type == GradeType.Standard)
            {
                // Seed an equivalent starting point from the linear gradient the first time over
                // (Linear's +I/2 top / -I/2 bottom IS a Standard grade with a linear shape).
                if (g.TopPercent.Value == 0 && g.BottomPercent.Value == 0
                    && Math.Abs(g.Inhomogeneity.Value) > 1e-12)
                {
                    g.TopPercent.Value = g.Inhomogeneity.Value / 2.0;
                    g.BottomPercent.Value = -g.Inhomogeneity.Value / 2.0;
                }

                bool wasFit = g.Inhomogeneity.Fit || g.TopPercent.Fit || g.BottomPercent.Fit;
                g.Inhomogeneity.Fit = false;
                g.TopPercent.Fit = wasFit;
                g.BottomPercent.Fit = wasFit;
            }
            else
            {
                // Preserve the SPAN when going back (Linear re-centers on the host index).
                if (Math.Abs(g.Inhomogeneity.Value) < 1e-12
                    && Math.Abs(g.TopPercent.Value - g.BottomPercent.Value) > 1e-12)
                {
                    g.Inhomogeneity.Value = Math.Clamp(
                        g.TopPercent.Value - g.BottomPercent.Value, g.Inhomogeneity.Min, g.Inhomogeneity.Max);
                }

                bool wasFit = g.TopPercent.Fit || g.BottomPercent.Fit || g.Inhomogeneity.Fit;
                g.TopPercent.Fit = false;
                g.BottomPercent.Fit = false;
                g.Inhomogeneity.Fit = wasFit;
            }
        });

        row.RebuildParameters();
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>Sets the Standard gradient's depth profile (how the void % moves from top to bottom).</summary>
    public void SetGradientProfile(LayerRowViewModel row, GradeProfile profile)
    {
        if (row?.Layer.Material is not GradedModel g || g.Profile == profile || RefuseWhileBusy()) return;

        _session.EditLayerInEverySample(row.Layer, l => { if (l.Material is GradedModel gl) gl.Profile = profile; });   // every sample's copy
        row.RebuildParameters();   // the section header shows the profile name
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>
    /// Sets the material for one direction of an anisotropic layer (ordinary XY or extraordinary Z; a biaxial
    /// layer's X, Y or Z), allowing each arm of the anisotropic "package" to use a different file/model.
    /// </summary>
    public void SetUniaxialDirectionMaterial(LayerRowViewModel row, IMaterialModel material, OpticalAxis arm)
    {
        if (row?.Layer?.Material is not UniaxialModel || material == null || RefuseWhileBusy()) return;
        _session.EditLayerInEverySample(row.Layer, l =>   // every sample's copy gets its own copy of the material
        {
            if (l.Material is not UniaxialModel uni) return;
            var mat = ReferenceEquals(l, row.Layer) ? material : material.DeepClone();
            if (arm == OpticalAxis.Z) uni.MaterialZ = mat;
            else if (arm == OpticalAxis.Y) uni.MaterialY = mat;
            else uni.MaterialXY = mat;
        });
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>Assigns constituent <paramref name="index"/> (0-based) of an EMA film. Any
    /// material kind works - the EMA wraps the standard material calculation.</summary>
    public void SetEmaConstituentMaterial(LayerRowViewModel row, IMaterialModel material, int index, string label = null)
    {
        if (row?.Layer?.Material is not EMAModel ema || material is null or EMAModel || RefuseWhileBusy()) return;
        if (index < 0 || index >= ema.Params.Constituents.Count) return;
        _session.EditLayerInEverySample(row.Layer, l =>   // every sample's copy gets its own copy of the material
        {
            if (l.Material is not EMAModel e || index >= e.Params.Constituents.Count) return;
            var mat = ReferenceEquals(l, row.Layer) ? material : material.DeepClone();
            var c = e.Params.Constituents[index];
            c.Material = mat;
            c.IsVoid = false;
            c.CoupledLayerIndex = -1;   // a real material replaces any coupling
            c.DisplayLabel = string.IsNullOrWhiteSpace(label) ? null : label;
            DisableConstituentFits(mat);
        });
        row.RebuildParameters();
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>Makes an EMA constituent VOID (n = 1) — e.g. a porosity mix.</summary>
    public void SetEmaConstituentVoid(LayerRowViewModel row, int index)
    {
        if (row?.Layer?.Material is not EMAModel ema || RefuseWhileBusy()) return;
        if (index < 0 || index >= ema.Params.Constituents.Count) return;
        _session.EditLayerInEverySample(row.Layer, l =>   // every sample's copy
        {
            if (l.Material is not EMAModel e || index >= e.Params.Constituents.Count) return;
            var c = e.Params.Constituents[index];
            c.Material = null;
            c.IsVoid = true;
            c.CoupledLayerIndex = -1;
            c.DisplayLabel = "Void";
        });
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>Couples an EMA constituent to another layer's optical constants (any layer but the EMA's own;
    /// the forward model computes the target first).</summary>
    public void SetEmaConstituentCoupled(LayerRowViewModel row, int index, int targetLayerIndex)
    {
        if (row?.Layer?.Material is not EMAModel ema || RefuseWhileBusy()) return;
        if (index < 0 || index >= ema.Params.Constituents.Count) return;
        var layers = _session.Model.Layers.Concat(_session.Model.BacksideLayers).ToList();   // combined index
        if (targetLayerIndex < 0 || targetLayerIndex >= layers.Count || targetLayerIndex == layers.IndexOf(row.Layer)) return;

        string label = $"= {layers[targetLayerIndex].Name}";
        _session.EditLayerInEverySample(row.Layer, l =>   // every sample's copy couples to its own target
        {
            if (l.Material is not EMAModel e || index >= e.Params.Constituents.Count) return;
            var c = e.Params.Constituents[index];
            c.Material = null;
            c.IsVoid = false;
            c.CoupledLayerIndex = targetLayerIndex;
            c.DisplayLabel = label;
        });
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>"Create EMA": wraps the layer's current material as constituent 1 of a new
    /// effective-medium mix (material 2 stays blank, %Mat2 is the fit parameter).</summary>
    public void WrapLayerInEma(LayerRowViewModel row)
    {
        if (row?.Layer is not { } layer) return;
        if (layer.Material is EMAModel or VoidModel or UniaxialModel or GradedModel or CoupledModel || RefuseWhileBusy()) return;

        _session.EditLayerInEverySample(layer, l =>   // every sample's copy (multi-sample: one structure)
        {
            if (l.Material is EMAModel or VoidModel or UniaxialModel or GradedModel or CoupledModel) return;
            var ema = LayerFactory.CreateEmaFilm();
            ema.Params.Constituents[0].Material = l.Material;
            ema.Params.Constituents[0].DisplayLabel = MaterialLabelFor(l);
            DisableConstituentFits(l.Material);
            l.Material = ema;
            l.Name = LayerFactory.FormatName(l.IsSubstrate, "EMA");
        });
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>"Remove EMA": restores constituent 1 as the layer's material.</summary>
    public void UnwrapEma(LayerRowViewModel row)
    {
        if (row?.Layer is not { } layer || layer.Material is not EMAModel { IsRoughness: false, IsInterfacialLayer: false } || RefuseWhileBusy()) return;
        _session.EditLayerInEverySample(layer, l =>   // every sample's copy (multi-sample: one structure)
        {
            if (l.Material is not EMAModel ema || ema.IsRoughness) return;
            var first = ema.Params.Constituents.Count > 0 ? ema.Params.Constituents[0] : null;
            l.Material = first?.Material ?? new CauchyModel(new CauchyParameters());
            string label = !string.IsNullOrWhiteSpace(first?.DisplayLabel) ? first.DisplayLabel : l.Material.DisplayName;
            l.Name = LayerFactory.FormatName(l.IsSubstrate, label);
        });
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>A material entering an EMA slot stops fitting its own parameterization —
    /// %Mat2 is the mix's fit knob. Individual constituent parameters can be re-enabled
    /// deliberately from the (collapsed) constituent group.</summary>
    private static void DisableConstituentFits(IMaterialModel material)
    {
        foreach (var p in LayerFactory.GetEditableParameters(material))
            p.Fit = false;
    }

    /// <summary>Layer names are the bare material/file label; strip only legacy prefixes
    /// ("Film - Al" / "Layer 2: Al" from older sessions) when present.</summary>
    private static string MaterialLabelFor(LayerModel layer)
    {
        string n = layer.Name ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(n, @"^(?:Layer \d+|Substrate|Film)\s*[:\-]\s*(.+)$");
        if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
            return m.Groups[1].Value.Trim();
        return string.IsNullOrWhiteSpace(n) ? layer.Material?.DisplayName ?? "material" : n;
    }

    public void SetEmaMethod(LayerRowViewModel row, EMAMethod method)
    {
        if (row?.Layer?.Material is not EMAModel ema || ema.Method == method || RefuseWhileBusy()) return;
        _session.EditLayerInEverySample(row.Layer, l => { if (l.Material is EMAModel e) e.Method = method; });   // every sample's copy
        row.RebuildParameters();
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    [RelayCommand]
    private void RemoveSelectedLayer()
    {
        if (SelectedRow == null || SelectedRow.IsSubstrate || RefuseWhileBusy()) return;

        // Deleting the roughness layer by hand is the same intent as switching Roughness off —
        // keep the toggle in sync (Rebuild re-raises RoughnessEnabled for the switch).
        if (SelectedRow.Layer.Material is EMAModel { IsRoughness: true })
            _session.Model.RoughnessEnabled = false;

        // A layer that is gone takes its optical properties off the n/k plot with it (its menu, where
        // "Clear optical comparison" lives, is gone too).
        _session.RemoveNkComparison(SelectedRow.Layer.Material);

        var before = CaptureStack(_session.Model);
        if (!_session.Model.Layers.Remove(SelectedRow.Layer))
            _session.Model.BacksideLayers.Remove(SelectedRow.Layer);
        FollowStructureChange(before, _session.Model);   // couplings follow the layers that moved down
        LayerFactory.RecalculateLayerIndices(_session.Model);
        _session.NotifyModelChanged();
        ScheduleGenerate();
    }

    /// <summary>
    /// Applies a drag-and-drop of a layer row after the Analysis panel has already reordered
    /// <see cref="Rows"/> (top row = topmost film, substrate below the films, backside films last):
    ///  - a film dropped among the films simply reorders the stack;
    ///  - a film dropped BELOW the substrate becomes the NEW substrate — the old substrate turns
    ///    into a normal film (default thickness 0) directly above it;
    ///  - Shift+drop below the substrate moves the film to the BACK of the substrate instead
    ///    (backside film; backside reflection is auto-enabled so the film has an effect);
    ///  - a backside film dragged back above the substrate becomes a front film again;
    ///  - backside films reorder among themselves.
    /// The substrate row itself cannot be dragged (cancelled at drag start); the roughness layer
    /// can be reordered but never becomes the substrate or a backside film.
    /// </summary>
    public void CompleteLayerDrag(LayerRowViewModel dragged, bool shiftHeld)
    {
        var model = _session.Model;
        var layer = dragged?.Layer;
        if (layer == null || model?.Layers == null || RefuseWhileBusy()) { Rebuild(); return; }   // the rows go back

        int subRow = -1;
        for (int i = 0; i < Rows.Count; i++)
            if (Rows[i].Layer?.IsSubstrate == true) { subRow = i; break; }

        // Split the dropped row order around the substrate row.
        var frontRows = new List<LayerModel>();   // top -> bottom
        var backRows = new List<LayerModel>();    // substrate -> outward
        if (RoughnessRow != null) frontRows.Add(RoughnessRow.Layer);   // pinned on top, not in the list
        foreach (var r in Rows)
        {
            var l = r.Layer;
            if (l == null || l.IsSubstrate) continue;
            if (subRow >= 0 && Rows.IndexOf(r) > subRow) backRows.Add(l);
            else frontRows.Add(l);
        }

        bool wasBackside = model.BacksideLayers.Contains(layer);
        bool nowBelow = subRow >= 0 && backRows.Contains(layer);
        bool isRough = layer.Material is EMAModel { IsRoughness: true };
        var before = CaptureStack(model);

        if (nowBelow && !wasBackside)
        {
            if (isRough) { Rebuild(); return; }   // roughness can be neither substrate nor backside

            if (shiftHeld)
            {
                // Shift+drop below the substrate: the film moves to the BACK of the substrate, at
                // the dropped position among any existing backside films. Backside films only have
                // an effect while backside reflection is on, so switch it on for the user.
                model.Layers.Remove(layer);
                model.BacksideLayers.Clear();
                model.BacksideLayers.AddRange(backRows);
                model.IncludeBacksideReflection = true;
            }
            else
            {
                // The dropped film becomes the substrate; the old substrate becomes a normal film
                // with a default thickness of 0 directly above the new substrate.
                var oldSub = model.Layers.FirstOrDefault(l => l.IsSubstrate);
                if (oldSub == null) { Rebuild(); return; }

                layer.IsSubstrate = true;
                layer.Thickness.Value = 1_000_000;   // substrate bulk thickness (backside attenuation only)
                layer.Thickness.Fit = false;

                oldSub.IsSubstrate = false;
                oldSub.Thickness.Value = 0.0;
                oldSub.Thickness.Fit = true;

                var newFront = new List<LayerModel> { layer, oldSub };
                for (int i = frontRows.Count - 1; i >= 0; i--)   // bottom -> top
                    if (!ReferenceEquals(frontRows[i], layer)) newFront.Add(frontRows[i]);

                model.Layers.Clear();
                model.Layers.AddRange(newFront);
            }
        }
        else if (wasBackside && nowBelow)
        {
            // Reorder among the backside films.
            model.BacksideLayers.Clear();
            model.BacksideLayers.AddRange(backRows);
        }
        else if (wasBackside)
        {
            // Backside film promoted back to a front film at the dropped position.
            model.BacksideLayers.Remove(layer);
            var newFront = new List<LayerModel>();
            var sub = model.Layers.FirstOrDefault(l => l.IsSubstrate);
            if (sub != null) newFront.Add(sub);
            for (int i = frontRows.Count - 1; i >= 0; i--) newFront.Add(frontRows[i]);
            model.Layers.Clear();
            model.Layers.AddRange(newFront);
        }
        else
        {
            // Plain film reorder above the substrate.
            var newFront = new List<LayerModel>();
            var sub = model.Layers.FirstOrDefault(l => l.IsSubstrate);
            if (sub != null) newFront.Add(sub);
            for (int i = frontRows.Count - 1; i >= 0; i--) newFront.Add(frontRows[i]);
            if (newFront.Count != model.Layers.Count) { Rebuild(); return; }   // row/model mismatch: bail out
            if (newFront.SequenceEqual(model.Layers)) { Rebuild(); return; }   // cancelled/no-op drop
            model.Layers.Clear();
            model.Layers.AddRange(newFront);
        }

        // Couplings name layers by position; follow the move.
        FollowStructureChange(before, model);

        LayerFactory.RecalculateLayerIndices(model);
        _session.NotifyModelChanged();   // records undo + rebuilds the rows
        ScheduleGenerate();
        SelectedRow = FindRow(layer) ?? SelectedRow;
    }

    // ---- Couplings through structure changes ---------------------------------------------------------
    // Every structure change (add, remove, move, roughness) captures the stack first and then makes the layer and
    // parameter couplings follow their layers (StackCouplings).

    private static StackCouplings.Before CaptureStack(ModelObject m) => StackCouplings.Capture(m);

    /// <summary>After a structure change: layer and parameter couplings keep pointing at the same layers, including the
    /// other beam splitters' (System Model) or samples' (multi-sample) couplings to this model. In multi-sample mode the
    /// other samples take the same change first, each moving its own layers (so per-sample values stay with them).</summary>
    private void FollowStructureChange(StackCouplings.Before before, ModelObject m)
    {
        if (_session.CurrentSystemModel is { } sys && _session.SystemActiveChip >= 0)
        {
            int chip = _session.SystemActiveChip;
            StackCouplings.Follow(before, m, chip, sys.BeamSplitters.Where((_, i) => i != chip).Select(c => c.Model));
        }
        else if (_session.IsMultiSample && ReferenceEquals(m, _session.Model))
        {
            _session.FollowStructureInEverySample(before);
        }
        else
        {
            StackCouplings.Follow(before, m);
        }
    }

    /// <summary>Moves a front film to the back of the substrate (outermost backside film); backside reflection is
    /// switched on, as backside films only act with it.</summary>
    public void MoveLayerToBack(LayerRowViewModel row)
    {
        var model = _session.Model;
        if (row?.Layer is not { IsSubstrate: false } layer || layer.Material is EMAModel { IsRoughness: true }
            || !model.Layers.Contains(layer) || RefuseWhileBusy()) return;
        var before = CaptureStack(model);
        model.Layers.Remove(layer);
        model.BacksideLayers.Add(layer);
        model.IncludeBacksideReflection = true;
        AfterStructureChange(before, layer);
    }

    /// <summary>Moves a backside film to the front, directly on the substrate.</summary>
    public void MoveLayerToFront(LayerRowViewModel row)
    {
        var model = _session.Model;
        if (row?.Layer is not { } layer || !model.BacksideLayers.Contains(layer) || RefuseWhileBusy()) return;
        var before = CaptureStack(model);
        model.BacksideLayers.Remove(layer);
        int sub = model.Layers.FindIndex(l => l.IsSubstrate);
        model.Layers.Insert(sub + 1, layer);
        AfterStructureChange(before, layer);
    }

    private void AfterStructureChange(StackCouplings.Before before, LayerModel select)
    {
        FollowStructureChange(before, _session.Model);
        LayerFactory.RecalculateLayerIndices(_session.Model);
        _session.NotifyModelChanged();
        ScheduleGenerate();
        SelectedRow = FindRow(select) ?? SelectedRow;
    }

    /// <summary>True when the model currently has no layers (nothing to clear).</summary>
    public bool IsModelEmpty => _session.Model == null || (_session.Model.Layers.Count == 0 && _session.Model.Element == null);

    /// <summary>Removes every layer from the model (keeps loaded data). Clear model, in the Model button's menu.</summary>
    public void ClearModel()
    {
        if (RefuseWhileBusy()) return;
        _session.ClearModel();          // clears layers + n/k comparisons, raises ModelChanged (rebuilds rows)
        SelectedRow = null;
        _lastSelectedLayerIndex = -1;
        ScheduleGenerate();
    }

    // ---- Optical-constant extraction ------------------------------------

    /// <summary>True when point-by-point (nk) extraction is applicable (any ellipsometry or reflectance data).</summary>
    public bool CanPointByPoint => _session.CanPointByPoint;

    /// <summary>Point-by-point (nk) extraction of the given layer (ellipsometry + reflectance union, thickness fixed).</summary>
    public Task ExtractNkAsync(LayerRowViewModel row)
        => RunExtractionAsync(row, AnalysisSession.ExtractMethod.PointByPoint, 0.0);

    /// <summary>Gaussian-basis extraction of the given layer (works with combined R + ellipsometry).</summary>
    public Task ExtractGaussianAsync(LayerRowViewModel row, double spacingEv)
        => RunExtractionAsync(row, AnalysisSession.ExtractMethod.GaussianBasis, spacingEv);

    /// <summary>Combined pipeline: Gaussian basis -> full-spectrum nk -> rebuilt Oscillator -> data fit -> final nk.</summary>
    public Task ExtractGaussianNkRefineAsync(LayerRowViewModel row, double spacingEv)
        => RunExtractionAsync(row, AnalysisSession.ExtractMethod.GaussianNkRefine, spacingEv);

    /// <summary>Sparse Gaussian basis pursuit fit directly to the data; oscillator count chosen automatically by BIC.</summary>
    public Task ExtractSparsePursuitAsync(LayerRowViewModel row, double spacingEv)
        => RunExtractionAsync(row, AnalysisSession.ExtractMethod.SparsePursuit, spacingEv);

    /// <summary>B-spline UV-march extraction: convert to a KK B-spline and fit eps2 nodes one at a time
    /// from the transparent edge into the UV (warm-started, transparent nodes held at zero).</summary>
    public Task ExtractBSplineMarchAsync(LayerRowViewModel row, double spacingEv)
        => RunExtractionAsync(row, AnalysisSession.ExtractMethod.BSplineMarch, spacingEv);

    /// <summary>B-spline extraction pipeline: single-node B-spline march from the transparent Cauchy fit
    /// -> auto-oscillator -> fit -> try alternate models (roughness / grading / both). Ends as a fitted
    /// Oscillator, possibly graded and/or under a roughness layer.</summary>
    public async Task RunBSplineExtractionAsync(LayerRowViewModel row, double spacingEv)
    {
        if (row?.Layer == null || RefuseWhileBusy()) return;
        int idx = _session.Model.Layers.IndexOf(row.Layer);
        if (idx < 0) return;

        IsBusy = true;
        IsExtracting = true;
        FitStatus = "B-spline extraction...";
        _extractCts = new System.Threading.CancellationTokenSource();
        try
        {
            var progress = new Action<string>(msg => RunOnUi(() => FitStatus = msg));
            await _session.RunBSplineExtractionAsync(idx, spacingEv, progress, _extractCts.Token);
            FitStatus = _extractCts.IsCancellationRequested
                ? $"B-spline extraction cancelled. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}."
                : $"B-spline extraction complete. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}.";
        }
        catch (Exception ex)
        {
            FitStatus = $"B-spline extraction failed: {ex.Message}";
        }
        finally
        {
            _extractCts.Dispose();
            _extractCts = null;
            IsExtracting = false;
            IsBusy = false;
        }
    }

    /// <summary>Full automated pipeline: B-spline march -> auto-oscillator -> fit -> point-by-point n,k
    /// -> auto-oscillator -> fit. Ends as a fitted Oscillator.</summary>
    public async Task RunMultiStepExtractionAsync(LayerRowViewModel row, double spacingEv, bool smoothNk)
    {
        if (row?.Layer == null || RefuseWhileBusy()) return;
        int idx = _session.Model.Layers.IndexOf(row.Layer);
        if (idx < 0) return;

        IsBusy = true;
        IsExtracting = true;
        FitStatus = "Multi-step extraction...";
        _extractCts = new System.Threading.CancellationTokenSource();
        try
        {
            var progress = new Action<string>(msg => RunOnUi(() => FitStatus = msg));
            await _session.RunMultiStepExtractionAsync(idx, spacingEv, smoothNk, progress, _extractCts.Token);
            FitStatus = _extractCts.IsCancellationRequested
                ? $"Multi-step extraction cancelled. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}."
                : $"Multi-step extraction complete. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}.";
        }
        catch (Exception ex)
        {
            FitStatus = $"Multi-step extraction failed: {ex.Message}";
        }
        finally
        {
            _extractCts.Dispose();
            _extractCts = null;
            IsExtracting = false;
            IsBusy = false;
        }
    }

    /// <summary>Misfit-guided oscillator refinement: add Gaussians where the model misses the data, refit.</summary>
    public async Task RefineByMisfitAsync(LayerRowViewModel row, double spacingEv)
    {
        if (row?.Layer == null || RefuseWhileBusy()) return;
        int idx = _session.Model.Layers.IndexOf(row.Layer);
        if (idx < 0) return;

        IsBusy = true;
        IsExtracting = true;
        FitStatus = "Misfit refine...";
        _extractCts = new System.Threading.CancellationTokenSource();
        try
        {
            var progress = new Action<string>(msg => RunOnUi(() => FitStatus = msg));
            await _session.RefineByMisfitAsync(idx, spacingEv, maxAdd: 8, progress, _extractCts.Token);
            FitStatus = $"Misfit refine complete. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}.";
        }
        catch (Exception ex)
        {
            FitStatus = $"Misfit refine failed: {ex.Message}";
        }
        finally
        {
            _extractCts.Dispose();
            _extractCts = null;
            IsExtracting = false;
            IsBusy = false;
        }
    }

    /// <summary>Converts the layer's material to a KK B-spline seeded from its current dispersion (e.g. a Cauchy fit).</summary>
    public async Task ConvertToBSplineAsync(LayerRowViewModel row, double nodeSpacingEv)
    {
        if (row?.Layer == null || RefuseWhileBusy()) return;
        int idx = _session.Model.Layers.IndexOf(row.Layer);
        if (idx < 0) return;

        IsBusy = true;
        FitStatus = "Converting to B-spline...";
        try
        {
            await _session.ConvertLayerToBSplineAsync(idx, nodeSpacingEv);
            FitStatus = $"Converted to B-spline. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}.";
        }
        catch (Exception ex)
        {
            FitStatus = $"Convert failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private System.Threading.CancellationTokenSource? _extractCts;

    [ObservableProperty]
    private bool _isExtracting;

    private async Task RunExtractionAsync(LayerRowViewModel row, AnalysisSession.ExtractMethod method, double spacingEv)
    {
        if (row?.Layer == null || RefuseWhileBusy()) return;
        int idx = _session.Model.Layers.IndexOf(row.Layer);
        if (idx < 0) return;

        IsBusy = true;
        IsExtracting = true;
        FitStatus = "Extracting...";
        _extractCts = new System.Threading.CancellationTokenSource();
        try
        {
            var progress = new Action<string>(msg => RunOnUi(() => FitStatus = msg));
            await _session.ExtractOpticalConstantsAsync(idx, method, spacingEv, progress, _extractCts.Token);
            string ledState = _session.LedCorrectionStatus;
            FitStatus = _extractCts.IsCancellationRequested
                ? $"Extraction cancelled. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}. {ledState}"
                : $"Extraction complete. RMSE = {Services.UnitConverter.Format(_session.ComputeCurrentMse())}. {ledState}";
        }
        catch (Exception ex)
        {
            FitStatus = $"Extraction failed: {ex.Message}";
        }
        finally
        {
            _extractCts.Dispose();
            _extractCts = null;
            IsExtracting = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task GenerateAsync() => await _session.GenerateAsync();

    [RelayCommand(CanExecute = nameof(CanFit))]
    private async Task FitAsync()
    {
        IsBusy = true;
        FitStatus = FittingText;
        IsElementFitting = _session.IsElementMode;
        try
        {
            var outcome = await _session.FitAsync(_session.VisibleRangeMin, _session.VisibleRangeMax);
            // A retarder or polarizer model says how its fit went (or why it couldn't run: no Mueller measurement).
            if (_session.IsElementMode && _session.ElementFitMessage is { Length: > 0 } message) FitStatus = message;
            else if (outcome is { Succeeded: false, Cancelled: false, Message: { Length: > 0 } why }) FitStatus = why;   // why nothing was fitted
        }
        catch (Exception ex)
        {
            AppLog.Error("Fit failed", ex);
            FitStatus = $"Fit failed: {ex.Message}";
        }
        finally
        {
            IsElementFitting = false;
            IsBusy = false;
        }
    }

    /// <summary>Replaces the model with a new Mueller element model (a retarder or a polarizer) for the current Mueller matrix
    /// measurement, in one undo step: the Analysis panel then shows its editor in place of the layer stack.</summary>
    public void LoadElementModel(FilmSenseStudio.Model.Elements.ElementKind kind)
    {
        // A beam splitter's plate is a layer model: a retarder or polarizer there breaks the System fit and the Matrix tab.
        if (_session.IsSystemMode)
        {
            FitStatus = "Mueller element models are not available in System Model mode.";
            return;
        }
        if (RefuseWhileBusy()) return;

        _session.NewElementModel(kind);
        _lastSelectedLayerIndex = -1;
        FitStatus = _session.CurrentMueller is null
            ? "Open or measure a Mueller matrix measurement to fit the model to."
            : "Set what to fit (right-click a value), then Fit.";
        ScheduleGenerate();
    }

    private System.Threading.CancellationTokenSource? _mapFitCts;

    [ObservableProperty]
    private bool _isMapFitting;

    /// <summary>
    /// Sequential map fit: fits every map point in order, one point at a time, each starting from
    /// the previous point's fitted values. Per-point results become map quantities (replacing the
    /// file's stored results). Cancellable between points.
    /// </summary>
    public async Task FitMapDataAsync()
    {
        if (RefuseWhileBusy()) return;
        if (_session.CurrentMap == null)
        {
            FitStatus = "No mapping data loaded.";
            return;
        }

        IsBusy = true;
        IsMapFitting = true;
        FitStatus = "Fitting map...";
        _mapFitCts = new System.Threading.CancellationTokenSource();
        try
        {
            int total = _session.CurrentMap.Points.Count;
            int n = await _session.FitMapAsync(msg => RunOnUi(() => FitStatus = msg), _mapFitCts.Token);
            FitStatus = n < total
                ? $"Map fit cancelled after {n} of {total} points."
                : $"Map fit complete ({n} points).";

            // Show the first fitted parameter (typically thickness) on the map right away.
            if (n > 0)
                AppServices.Map.ShowFirstFitResult();
        }
        catch (Exception ex)
        {
            FitStatus = $"Map fit failed: {ex.Message}";
        }
        finally
        {
            _mapFitCts.Dispose();
            _mapFitCts = null;
            IsMapFitting = false;
            IsBusy = false;
        }
    }

    [ObservableProperty]
    private bool _isDynamicFitting;

    partial void OnIsDynamicFittingChanged(bool value) => OnCancelKindChanged();

    /// <summary>
    /// Sequential dynamic-series fit: fits every time point in order (or reverse when
    /// <paramref name="backwards"/> is true), each warm-started from the previous point's fit. Per-point
    /// results become the Dynamic-tab fit-result params; the model is left at the final fitted point.
    /// Cancellable between points.
    /// </summary>
    public async Task FitDynamicDataAsync(bool backwards)
    {
        if (RefuseWhileBusy()) return;
        if (!_session.HasDynamicData)
        {
            FitStatus = "No dynamic time series loaded.";
            return;
        }

        IsBusy = true;
        IsDynamicFitting = true;
        FitStatus = backwards ? "Fitting dynamic data (backwards)..." : "Fitting dynamic data...";
        _mapFitCts = new System.Threading.CancellationTokenSource();
        try
        {
            int total = _session.DynamicPointCount;
            int n = await _session.FitDynamicAsync(backwards, msg => RunOnUi(() => FitStatus = msg), _mapFitCts.Token);
            FitStatus = n < total
                ? $"Dynamic fit cancelled after {n} of {total} points."
                : $"Dynamic fit complete ({n} points).";
        }
        catch (Exception ex)
        {
            FitStatus = $"Dynamic fit failed: {ex.Message}";
        }
        finally
        {
            _mapFitCts.Dispose();
            _mapFitCts = null;
            IsDynamicFitting = false;
            IsBusy = false;
        }
    }

    /// <summary>True while a cancellable long operation (a fit that has run for a moment, a map/dynamic fit or an
    /// extraction) is running: the status row shows its Cancel.</summary>
    public bool IsCancellable => IsMapFitting || IsExtracting || IsDynamicFitting || IsElementFitting || IsFitCancellable;

    /// <summary>A retarder or polarizer fit is running (its Peaks search can take seconds): Cancel stops it.</summary>
    [ObservableProperty]
    private bool _isElementFitting;

    partial void OnIsElementFittingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCancellable));
        OnCancellableFitChanged();
    }

    partial void OnIsMapFittingChanged(bool value) => OnCancelKindChanged();

    partial void OnIsExtractingChanged(bool value) => OnCancelKindChanged();

    private void OnCancelKindChanged()
    {
        OnPropertyChanged(nameof(IsCancellable));
        OnPropertyChanged(nameof(CancelToolTip));
    }

    /// <summary>
    /// A fit that Cancel stops (the session's own: the Fit button, Auto-Fit after a measurement, the report's Refit; or an
    /// element fit) has run for half a second: the Fit button is its Cancel until it ends, and the status row shows Cancel.
    /// </summary>
    [ObservableProperty]
    private bool _isFitCancellable;

    partial void OnIsFitCancellableChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCancellable));
        OnPropertyChanged(nameof(FitButtonGlyph));
        OnPropertyChanged(nameof(FitButtonToolTip));
        OnPropertyChanged(nameof(CancelToolTip));
        FitOrCancelCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A fit that Cancel stops has started or ended: half a second into it the Fit button offers Cancel.</summary>
    private void OnCancellableFitChanged()
    {
        _fitCancelTimer.Stop();
        if (_session.CanCancelFit || IsElementFitting) _fitCancelTimer.Start();
        else IsFitCancellable = false;
    }

    /// <summary>The Fit button's icon: Fit, or Stop while it is the running fit's Cancel.</summary>
    public string FitButtonGlyph => IsFitCancellable ? "" : "";

    public string FitButtonToolTip => IsFitCancellable
        ? "Stop the fit (Esc). The progress so far is kept; undo goes back to the model before the fit."
        : "Fit model to data. Right-click for map fitting.";

    /// <summary>The status row's Cancel: every operation keeps what it has done (a fit: its best values so far).</summary>
    public string CancelToolTip => IsMapFitting || IsExtracting || IsDynamicFitting
        ? "Stop the running operation (results so far are kept)"
        : "Stop the fit (Esc). The progress so far is kept; undo goes back to the model before the fit.";

    /// <summary>Cancels the running fit, map or dynamic fit or optical-constant extraction; each keeps the results so far.</summary>
    [RelayCommand]
    private void Cancel()
    {
        _mapFitCts?.Cancel();
        _extractCts?.Cancel();
        _session.CancelFit();
        _session.CancelElementFit();
    }

    /// <summary>Esc: cancels the running fit and takes the key; false (the key is not ours) when no fit runs that Cancel stops.</summary>
    private bool CancelFitByKey()
    {
        if (!_session.CanCancelFit && !IsElementFitting) return false;
        _session.CancelFit();
        _session.CancelElementFit();
        return true;
    }

    /// <summary>The Fit button: Fit, and while a fit runs that it can cancel (<see cref="IsFitCancellable"/>), that fit's
    /// Cancel. One button, so Cancel is where the pointer already is.</summary>
    [RelayCommand(CanExecute = nameof(CanFitOrCancel))]
    private void FitOrCancel()
    {
        if (IsFitCancellable) Cancel();
        else if (FitCommand.CanExecute(null)) FitCommand.Execute(null);
    }

    private bool CanFitOrCancel() => IsFitCancellable || CanFit();

    private bool CanFit() => !IsBusy && !_session.IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        FitCommand.NotifyCanExecuteChanged();
        FitOrCancelCommand.NotifyCanExecuteChanged();
    }

    private const string FittingText = "Fitting...";
    private string? _statusBeforeBusy;

    /// <summary>True, with a note in the status line, while a fit or another long operation is changing the model:
    /// the structure stays as it is until it ends (the operation would go on fitting the old one).</summary>
    private bool RefuseWhileBusy()
    {
        if (!IsBusy && !_session.IsBusy) return false;
        FitStatus = AnalysisSession.BusyMessage;
        return true;
    }

    // Selecting a layer points the optical-properties (n/k) plot at that layer.
    partial void OnSelectedRowChanged(LayerRowViewModel? value)
    {
        foreach (var r in AllRows) r.IsSelected = ReferenceEquals(r, value);   // its parameters open under it
        OnPropertyChanged(nameof(IsRoughnessSelected));
        if (value?.Layer == null || _session.Model == null) return;
        int idx = _session.Model.Layers.IndexOf(value.Layer);
        if (idx < 0) return;

        _lastSelectedLayerIndex = idx;
        if (_session.OpticalPropertiesLayerIndex == idx) return;

        _session.OpticalPropertiesLayerIndex = idx;
        // Selecting a layer shows the full overlay again (XY + Z for uniaxial).
        _session.OpticalPropertiesAxis = OpticalAxis.Both;
        // Just recompute the n/k curve (no forward model); works with or without measured data.
        if (_rebuilding) _session.ComputeOpticalProperties();
        else _session.RefreshOpticalProperties();
    }

    /// <summary>Adds this row's layer material to the n/k plot's comparison overlay (no-op for the
    /// substrate-less/invalid case or a duplicate material).</summary>
    public void AddNkComparison(LayerRowViewModel row)
    {
        if (row?.Layer == null || _session.Model == null) return;
        int idx = _session.Model.Layers.IndexOf(row.Layer);
        if (idx < 0) return;
        _session.AddNkComparison(idx);
    }

    /// <summary>Clears all n/k comparison overlays.</summary>
    public void ClearNkComparison() => _session.ClearNkComparisons();

    /// <summary>Graphs the optical properties of a single direction of an anisotropic layer (XY or Z; a biaxial
    /// layer's X, Y or Z).</summary>
    public void GraphDirectionOpticalProperties(LayerRowViewModel row, OpticalAxis arm)
    {
        if (row?.Layer == null || _session.Model == null) return;
        int idx = _session.Model.Layers.IndexOf(row.Layer);
        if (idx < 0) return;

        _session.OpticalPropertiesLayerIndex = idx;
        _session.OpticalPropertiesAxis = arm == OpticalAxis.Both ? OpticalAxis.XY : arm;
        _session.RefreshOpticalProperties();
    }

    public void OpenModel(string path)
    {
        _session.LoadModel(path);
        ScheduleGenerate();
    }

    /// <summary>Opens a model built elsewhere (a converted FS-1 model) exactly like a model file.</summary>
    public void OpenModel(ModelObject model)
    {
        _session.LoadModel(model);
        ScheduleGenerate();
    }

    public void SaveModel(string path) => _session.SaveModel(path);

    /// <summary>Replaces the model with one of <see cref="PrebuiltModels"/> (one undo step) and selects its film.</summary>
    public void LoadPrebuiltModel(string name)
    {
        var model = PrebuiltModels.Build(name);
        _session.ApplyModel(model, $"Before {name}");
        _lastSelectedLayerIndex = -1;
        SelectedRow = Rows.FirstOrDefault(r => !r.IsSubstrate) ?? SelectedRow;
        ScheduleGenerate();
    }

    /// <summary>The eye on an oscillator group: switches that oscillator off or back on.</summary>
    public void ToggleOscillator(ParamGroupViewModel group)
    {
        if (group?.Oscillator is not { } osc || group.Owner is not { } row || RefuseWhileBusy()) return;
        bool enabled = !osc.Enabled;
        int layer = _session.Model.Layers.IndexOf(row.Layer);
        if (layer >= 0)
        {
            _session.SetOscillatorEnabled(layer, group.OscillatorIndex, enabled);   // every sample; rebuilds the rows
        }
        else
        {
            osc.Enabled = enabled;   // a backside film: only this model has it
            group.RefreshOscillatorState();
        }

        FitStatus = $"Oscillator {group.OscillatorIndex + 1} of {row.Name} switched {(enabled ? "on" : "off")}.";
        ScheduleGenerate();
    }

    /// <summary>The trash can on an oscillator group: deletes that oscillator.</summary>
    public void DeleteOscillator(ParamGroupViewModel group)
    {
        if (group?.Oscillator is null || group.Owner is not { } row || RefuseWhileBusy()) return;
        int layer = _session.Model.Layers.IndexOf(row.Layer);
        if (layer >= 0)
        {
            _session.DeleteOscillator(layer, group.OscillatorIndex);   // every sample; rebuilds the rows
        }
        else if (row.OscillatorHost is { } g && group.OscillatorIndex < g.Params.Oscillators.Count)
        {
            g.Params.Oscillators.RemoveAt(group.OscillatorIndex);
            row.RebuildParameters();
        }

        FitStatus = $"Oscillator {group.OscillatorIndex + 1} deleted from {row.Name} (Ctrl+Z to undo).";
        ScheduleGenerate();
    }

    /// <summary>The ε₂ header's Add: a new oscillator of <paramref name="kind"/> at the end of the layer's list.</summary>
    public void AddOscillator(LayerRowViewModel row, Model.Oscillators.OscillatorType kind)
    {
        if (row?.OscillatorHost is not { } g || RefuseWhileBusy()) return;
        int layer = _session.Model.Layers.IndexOf(row.Layer);
        if (layer >= 0)
        {
            _session.AddOscillator(layer, kind);   // every sample; rebuilds the rows
        }
        else
        {
            g.Params.Oscillators.Add(AnalysisSession.NewOscillator(kind));   // a backside film: only this model has it
            row.RebuildParameters();
        }

        FitStatus = $"Oscillator {g.Params.Oscillators.Count} added to {row.Name} (Ctrl+Z to undo).";
        ScheduleGenerate();
    }

    /// <summary>The layers kept open (by layer, so a rebuild of the rows keeps them open).</summary>
    private readonly HashSet<LayerModel> _keptOpen = new();

    /// <summary>Shift+click on a layer, or its menu's Keep open: its parameters stay open (or close again).</summary>
    public void ToggleKeepOpen(LayerRowViewModel row)
    {
        if (row == null) return;
        row.KeepOpen = !row.KeepOpen;
        if (row.KeepOpen) _keptOpen.Add(row.Layer);
        else _keptOpen.Remove(row.Layer);
    }

    private void Rebuild()
    {
        RefreshBacksideSuppression();
        _rebuilding = true;
        var prevLayer = SelectedRow?.Layer;
        int prevIndex = _lastSelectedLayerIndex;
        Rows.Clear();
        RoughnessRow = null;

        // Display top-to-bottom: topmost film first, substrate last (Layers[0] is substrate). A
        // roughness layer on top goes to the ambient slot above the list instead.
        for (int i = _session.Model.Layers.Count - 1; i >= 0; i--)
        {
            var row = new LayerRowViewModel(_session.Model.Layers[i]) { KeepOpen = _keptOpen.Contains(_session.Model.Layers[i]) };
            row.Edited = ScheduleGenerate;
            if (i == _session.Model.Layers.Count - 1 && row.IsRoughnessRow && !row.IsSubstrate)
                RoughnessRow = row;
            else
            {
                row.ShadeIndex = Rows.Count;
                Rows.Add(row);
            }
        }

        // Backside films render BELOW the substrate (list order = substrate outward).
        foreach (var bl in _session.Model.BacksideLayers)
        {
            var row = new LayerRowViewModel(bl, isBackside: true) { KeepOpen = _keptOpen.Contains(bl) };
            row.Edited = ScheduleGenerate;
            row.ShadeIndex = Rows.Count;
            Rows.Add(row);
        }

        // Preserve the selection across rebuilds: prefer the same layer object, then the same stack
        // position (so switching sample chips keeps e.g. layer 2 selected), then the first film.
        SelectedRow = FindRow(prevLayer)
                      ?? (prevIndex >= 0 && prevIndex < _session.Model.Layers.Count
                          ? FindRow(_session.Model.Layers[prevIndex])
                          : null)
                      ?? Rows.FirstOrDefault(r => !r.IsSubstrate)
                      ?? Rows.FirstOrDefault();
        _rebuilding = false;

        OnPropertyChanged(nameof(LedCorrection));
        OnPropertyChanged(nameof(MuellerModeling));
        OnPropertyChanged(nameof(StandardModeling));
        OnPropertyChanged(nameof(BacksideReflection));
        OnPropertyChanged(nameof(TransmissionEllipsometry));
        OnPropertyChanged(nameof(BacksidePercent));
        OnPropertyChanged(nameof(BacksidePercentFit));
        OnPropertyChanged(nameof(NonUniformityEnabled));
        OnPropertyChanged(nameof(NonUniformityPercent));
        OnPropertyChanged(nameof(NonUniformityFit));
        OnPropertyChanged(nameof(AngleSpreadEnabled));
        OnPropertyChanged(nameof(AngleSpreadDeg));
        OnPropertyChanged(nameof(AngleSpreadFit));
        OnPropertyChanged(nameof(IncludeDepolarization));
        OnPropertyChanged(nameof(RoughnessEnabled));
        OnPropertyChanged(nameof(HasSubstrate));
        OnPropertyChanged(nameof(AngleOffset));
        OnPropertyChanged(nameof(FitAngleOffset));
        RefreshWavelengthShift();
        // Delta offsets: a fit writes their values straight into the model (and raises ModelChanged), so the
        // boxes must re-read them here too, or they keep showing the pre-fit value.
        OnPropertyChanged(nameof(DeltaOffsetEnabled));
        OnPropertyChanged(nameof(DeltaOffset1));
        OnPropertyChanged(nameof(DeltaOffset1Fit));
        OnPropertyChanged(nameof(DeltaOffset1IsMSA));
        OnPropertyChanged(nameof(DeltaOffset2));
        OnPropertyChanged(nameof(DeltaOffset2Fit));
        OnPropertyChanged(nameof(DeltaOffset2IsMSA));
        // A model swap (Open Model / undo restore) fires ModelChanged only; the intensity-fit flag
        // lives on the model, so re-query the checkbox here or it shows the previous model's state.
        OnPropertyChanged(nameof(EnableIntensityFit));
        OnPropertyChanged(nameof(ShowIntensityFitWeight));
    }

    private void OnPropertyChangedAll()
    {
        foreach (var r in AllRows) r.RefreshValues();
    }

    private void ScheduleGenerate()
    {
        if (_rebuilding) return;
        _generateTimer.Stop();
        _generateTimer.Start();
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }
}
