using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Tutorial;

/// <summary>Orchestrates active tutorials: start/stop, step advance, completion monitoring.</summary>
public sealed class TutorialService
{
    private readonly AnalysisSession _session;
    private bool _subscribed;
    private bool _addFlyoutOpened;
    private bool _fileFlyoutOpened;
    private bool _nkTabSelected;
    private bool _spectralTabSelected;
    private bool _layerSavedTabulated;
    private bool _resetInvoked;
    private bool _resetHistoryOpened;
    private bool _projectSaved;
    private bool _modelCleared;
    private bool _projectOpened;
    private bool _advancing;

    private double _baselineMse = double.NaN;
    private double _afterMse = double.NaN;
    private DateTime _stepEnteredUtc = DateTime.UtcNow;
    private DateTime? _delayedAdvanceUtc;
    private string? _activeStruggleTip;
    private bool _cKeepPath;
    private bool _roughKeepPath;
    private bool _hideCardForWorking;
    private bool _parkCardForArrows;
    private bool _materialLibraryOpened;

    public TutorialService(AnalysisSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public TutorialDefinition? ActiveTutorial { get; private set; }
    public int StepIndex { get; private set; } = -1;
    public TutorialStep? CurrentStep =>
        ActiveTutorial is { } t && StepIndex >= 0 && StepIndex < t.Steps.Count
            ? t.Steps[StepIndex]
            : null;

    public bool IsActive => ActiveTutorial is not null && CurrentStep is not null;
    public string? ActiveSamplePath { get; private set; }

    /// <summary>Folder of the project file saved during this tutorial run (for Open Project).</summary>
    public string? LastSavedProjectFolder { get; private set; }

    public bool PreferExamplesFolderForOpen
        => IsActive && CurrentStep?.Completion == TutorialCompletionKind.SampleFileOpened;

    /// <summary>When opening a project in the tutorial, start the picker in the save folder.</summary>
    public bool PreferLastProjectFolderForOpen
        => IsActive
           && CurrentStep?.Completion == TutorialCompletionKind.ProjectOpened
           && !string.IsNullOrEmpty(LastSavedProjectFolder);

    public string? ActiveStruggleTip => _activeStruggleTip;
    public TimeSpan TimeOnStep => DateTime.UtcNow - _stepEnteredUtc;

    /// <summary>True after the user starts scrolling/nudging on a HideWhileWorking step.</summary>
    public bool HideCardForWorking => _hideCardForWorking;

    /// <summary>True when the user nudged with keyboard arrows — park the coach off the plot.</summary>
    public bool ParkCardForArrows => _parkCardForArrows;

    public double BaselineMse => _baselineMse;
    public double AfterMse => _afterMse;

    /// <summary>Peak-matching overlays for the active scroll-coaching step.</summary>
    private bool _peakGuidesReleased;

    /// <summary>Shows the peak-match guide lines. Called by the coach host once the narration has
    /// introduced them (or immediately when narration is muted) — the lines never pop in the
    /// instant the step starts.</summary>
    public void ReleasePeakGuides()
    {
        if (_peakGuidesReleased) return;
        _peakGuidesReleased = true;
        RaiseChanged();
    }

    public TutorialPeakGuideKind PeakGuideKind => !_peakGuidesReleased ? TutorialPeakGuideKind.None : CurrentStep?.Id switch
    {
        "scroll-thickness" or "scroll-thickness-refine" => TutorialPeakGuideKind.WavelengthPeak,
        "scroll-a" => TutorialPeakGuideKind.AmplitudePeak,
        _ => TutorialPeakGuideKind.None,
    };

    public event EventHandler? Changed;
    public event EventHandler<TutorialPrepareAction>? PrepareRequested;

    /// <summary>
    /// Set by the coach host: true while step narration is actively speaking. Timed advances
    /// (AutoAdvanceSeconds, delayed transitions) HOLD until the voice finishes so the tutorial's
    /// own pacing never cuts the narrator mid-sentence — the flow follows the narrative.
    /// </summary>
    public Func<bool>? NarrationActiveProbe { get; set; }

    private bool NarrationActive => NarrationActiveProbe?.Invoke() == true;

    public async Task StartAsync(string tutorialId, int startIndex = 0)
    {
        var def = TutorialRegistry.Find(tutorialId)
                  ?? throw new InvalidOperationException($"Unknown tutorial '{tutorialId}'.");

        await StopInternalAsync(markComplete: false);

        if (!string.IsNullOrEmpty(def.SampleFileName))
            ActiveSamplePath = await TutorialSampleStore.EnsureTransparentFilmSampleAsync();
        else
            ActiveSamplePath = null;

        _session.ClearModel();
        LastSavedProjectFolder = null;
        ResetSignals();

        EnsureSubscribed();
        ActiveTutorial = def;
        StepIndex = Math.Clamp(startIndex, 0, def.Steps.Count - 1);
        MarkStepEntered();
        RaiseChanged();
        RequestPrepare();
        TryAdvanceFromState();
    }

    public string ResolveBody(TutorialStep step)
    {
        if (!step.ShowFitDiffComparison)
        {
            // Inject current Fit Diff into "note baseline" steps.
            if (step.Id.StartsWith("note-fitdiff", StringComparison.OrdinalIgnoreCase)
                && double.IsFinite(_baselineMse))
            {
                return $"{step.Body}\n\nCurrent Fit Diff: {Fmt(_baselineMse)}";
            }
            return step.Body;
        }

        double before = _baselineMse;
        double after = _afterMse;
        if (!double.IsFinite(before) || !double.IsFinite(after))
            return step.Body;

        double pct = before > 0 ? (before - after) / before * 100.0 : double.NaN;
        string verdict = ImprovedEnough(before, after)
            ? "Fit Diff dropped by ~20% or more — this complexity earned its place; keep it."
            : "~20% reduction was not achieved, so a Reset is needed to remove the unused complexity.";

        string head = string.IsNullOrWhiteSpace(step.Body) ? "" : step.Body + "\n\n";
        return $"{head}Fit Diff\nBefore: {Fmt(before)}\nAfter: {Fmt(after)}\nChange: {FmtPct(pct)}\n\n{verdict}";
    }

    public void SkipStep()
    {
        if (!IsActive || CurrentStep is { AllowSkip: false }) return;
        AdvanceTo(StepIndex + 1);
    }

    public void Next()
    {
        if (CurrentStep is null) return;
        if (CurrentStep.Completion == TutorialCompletionKind.ManualNext || CurrentStep.ShowNextButton)
            AdvanceTo(StepIndex + 1);
    }

    public void Exit() => _ = StopInternalAsync(markComplete: false);

    public void NotifyDataOpened(string? path)
    {
        if (!IsActive || CurrentStep?.Completion != TutorialCompletionKind.SampleFileOpened) return;
        if (TutorialSampleStore.IsSamplePath(path)
            || (!string.IsNullOrEmpty(ActiveSamplePath)
                && string.Equals(path, ActiveSamplePath, StringComparison.OrdinalIgnoreCase)))
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyFileFlyoutOpened()
    {
        if (!IsActive) return;
        _fileFlyoutOpened = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.FileFlyoutOpened)
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyAddLayerFlyoutOpened()
    {
        if (!IsActive) return;
        _addFlyoutOpened = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.AddLayerFlyoutOpened)
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyNkTabSelected()
    {
        if (!IsActive) return;
        _nkTabSelected = true;
        _spectralTabSelected = false;
        if (CurrentStep?.Completion != TutorialCompletionKind.NkTabSelected) return;

        // Park the coach clear of the n/k graph, then advance shortly after.
        if (CurrentStep.Id == "view-nk")
        {
            _parkCardForArrows = true;
            _delayedAdvanceUtc = DateTime.UtcNow.AddSeconds(2.2);
            RaiseChanged();
            return;
        }
        AdvanceTo(StepIndex + 1);
    }

    /// <summary>Park the coach when the user interacts with the Optical Properties plot.</summary>
    public void NotifyNkPlotInteraction()
    {
        if (!IsActive || CurrentStep?.Id is not ("view-nk" or "view-spectral")) return;
        if (_parkCardForArrows) return;
        _parkCardForArrows = true;
        RaiseChanged();
    }

    public void NotifySpectralTabSelected()
    {
        if (!IsActive) return;
        _spectralTabSelected = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.SpectralTabSelected)
            AdvanceTo(StepIndex + 1);
    }

    /// <summary>Set by the coach host while the save-layer demo drives the REAL menu/dialog with
    /// injected input: the real handlers fire their notifications mid-demo, and those must not
    /// end the step before the demonstration finishes.</summary>
    public bool SaveLayerDemoActive { get; set; }

    public void NotifySaveLayerInvoked(bool force = false)
    {
        if (!IsActive) return;
        if (SaveLayerDemoActive && !force) return;   // demo's own actions; the demo signals its end with force
        _layerSavedTabulated = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.SaveLayerInvoked)
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyResetInvoked()
    {
        if (!IsActive) return;
        _resetInvoked = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.ResetInvoked)
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyResetHistoryOpened()
    {
        if (!IsActive) return;
        _resetHistoryOpened = true;
        // Let the user actually read the history list before the Optical Properties FYI moves in.
        if (CurrentStep?.Completion == TutorialCompletionKind.ResetHistoryOpened)
            _delayedAdvanceUtc = DateTime.UtcNow.AddSeconds(3.2);
    }

    /// <summary>Call when the user scrolls/nudges a coached NumberBox — hides or parks the coach for plot work.</summary>
    public void NotifyWorkingInteraction(bool viaArrows = false)
    {
        if (!IsActive || CurrentStep?.Placement != TutorialCardPlacement.HideWhileWorking) return;
        bool changed = false;
        if (viaArrows)
        {
            if (!_parkCardForArrows) { _parkCardForArrows = true; changed = true; }
            // Keep the card visible but off to the side when using arrows.
            if (_hideCardForWorking) { _hideCardForWorking = false; changed = true; }
        }
        else
        {
            if (!_hideCardForWorking) { _hideCardForWorking = true; changed = true; }
            if (_parkCardForArrows) { _parkCardForArrows = false; changed = true; }
        }
        if (changed) RaiseChanged();
    }

    public void NotifyMaterialLibraryOpened()
    {
        if (!IsActive) return;
        _materialLibraryOpened = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.MaterialLibraryOpened)
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyProjectSaved(string? path = null)
    {
        if (!IsActive) return;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { LastSavedProjectFolder = System.IO.Path.GetDirectoryName(path); }
            catch { LastSavedProjectFolder = null; }
        }
        _projectSaved = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.ProjectSaved)
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyModelCleared()
    {
        if (!IsActive) return;
        _modelCleared = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.ModelCleared)
            AdvanceTo(StepIndex + 1);
    }

    public void NotifyProjectOpened()
    {
        if (!IsActive) return;
        _projectOpened = true;
        if (CurrentStep?.Completion == TutorialCompletionKind.ProjectOpened)
            AdvanceTo(StepIndex + 1);
    }

    public void PollProgress()
    {
        UpdateStruggleTip();
        if (_delayedAdvanceUtc is DateTime due && DateTime.UtcNow >= due && !NarrationActive)
        {
            _delayedAdvanceUtc = null;
            AdvanceTo(StepIndex + 1);
            return;
        }
        TryAutoAdvanceManual();
        TryAdvanceFromState();
    }

    private void TryAutoAdvanceManual()
    {
        var step = CurrentStep;
        if (step is null || step.Completion != TutorialCompletionKind.ManualNext) return;
        if (step.AutoAdvanceSeconds is not double sec || sec <= 0) return;
        if (TimeOnStep.TotalSeconds >= sec && !NarrationActive)
            AdvanceTo(StepIndex + 1);
    }

    private void UpdateStruggleTip()
    {
        var step = CurrentStep;
        if (step?.StruggleTip is null)
        {
            if (_activeStruggleTip is not null) { _activeStruggleTip = null; RaiseChanged(); }
            return;
        }

        string? tip = TimeOnStep.TotalSeconds >= 25 ? step.StruggleTip : null;
        if (TimeOnStep.TotalSeconds >= 55 && step.Completion == TutorialCompletionKind.ThicknessNearTarget)
            tip = "Watch the two vertical peak lines — Shift+scroll until they sit within a few nm of each other.";
        if (TimeOnStep.TotalSeconds >= 55 && step.Completion == TutorialCompletionKind.CauchyANearTarget)
            tip = "A is the index offset — fine-tune with Shift+Ctrl+scroll until the horizontal Ψ lines match.";

        if (tip != _activeStruggleTip) { _activeStruggleTip = tip; RaiseChanged(); }
    }

    private void ResetSignals()
    {
        _addFlyoutOpened = false;
        _fileFlyoutOpened = false;
        _nkTabSelected = false;
        _spectralTabSelected = false;
        _layerSavedTabulated = false;
        _resetInvoked = false;
        _resetHistoryOpened = false;
        _projectSaved = false;
        _modelCleared = false;
        _projectOpened = false;
        _delayedAdvanceUtc = null;
        _baselineMse = double.NaN;
        _afterMse = double.NaN;
        _activeStruggleTip = null;
        _cKeepPath = false;
        _roughKeepPath = false;
        _hideCardForWorking = false;
        _parkCardForArrows = false;
        _materialLibraryOpened = false;
    }

    private async Task StopInternalAsync(bool markComplete)
    {
        if (markComplete && ActiveTutorial is { } t)
            TutorialProgressStore.Current.MarkCompleted(t.Id);

        ActiveTutorial = null;
        StepIndex = -1;
        ActiveSamplePath = null;
        LastSavedProjectFolder = null;
        ResetSignals();
        Unsubscribe();
        RaiseChanged();
        await Task.CompletedTask;
    }

    private void AdvanceTo(int index)
    {
        if (ActiveTutorial is null || _advancing) return;
        _advancing = true;
        try
        {
            while (index < ActiveTutorial.Steps.Count)
            {
                var next = ActiveTutorial.Steps[index];
                // Skip the reject/reset chain when the term paid for itself.
                if (_cKeepPath && next.Id is "reset-c" or "reject-c")
                { index++; continue; }
                if (_roughKeepPath && next.Id is "reset-rough" or "reject-roughness")
                { index++; continue; }
                break;
            }

            if (index >= ActiveTutorial.Steps.Count)
            {
                _advancing = false;
                _ = StopInternalAsync(markComplete: true);
                return;
            }

            StepIndex = index;
            _addFlyoutOpened = false;
            _fileFlyoutOpened = false;
            _resetInvoked = false;
            _resetHistoryOpened = false;
            _hideCardForWorking = false;
            _parkCardForArrows = false;
            _materialLibraryOpened = false;
            _delayedAdvanceUtc = null;
            if (CurrentStep?.Completion != TutorialCompletionKind.NkTabSelected)
                _nkTabSelected = false;
            if (CurrentStep?.Completion != TutorialCompletionKind.SpectralTabSelected)
                _spectralTabSelected = false;
            if (CurrentStep?.Completion != TutorialCompletionKind.SaveLayerInvoked)
                _layerSavedTabulated = false;
            if (CurrentStep?.Completion != TutorialCompletionKind.ProjectSaved)
                _projectSaved = false;
            if (CurrentStep?.Completion != TutorialCompletionKind.ModelCleared)
                _modelCleared = false;
            if (CurrentStep?.Completion != TutorialCompletionKind.ProjectOpened)
                _projectOpened = false;

            // Snapshot baseline when entering a complexity-enable step (before C / roughness).
            if (CurrentStep?.Id is "enable-c" or "enable-roughness")
            {
                double cur = _session.ComputeCurrentMse();
                if (double.IsFinite(cur))
                    _baselineMse = cur;
            }

            MarkStepEntered();
            RaiseChanged();
            RequestPrepare();
        }
        finally
        {
            _advancing = false;
        }

        TryAdvanceFromState();
    }

    private void MarkStepEntered()
    {
        _stepEnteredUtc = DateTime.UtcNow;
        _activeStruggleTip = null;
        _peakGuidesReleased = false;
    }

    /// <summary>Re-raises the current step's prepare action. The coach host's poll uses this as a
    /// safety net for the save-layer showcase, whose one-shot step-entry event was seen to be
    /// missed at runtime.</summary>
    public void RequestPrepare()
    {
        if (CurrentStep is { Prepare: not TutorialPrepareAction.None } step)
            PrepareRequested?.Invoke(this, step.Prepare);
    }

    private void EnsureSubscribed()
    {
        if (_subscribed) return;
        _session.MeasuredChanged += OnSessionChanged;
        _session.ModelChanged += OnSessionChanged;
        _session.GeneratedChanged += OnSessionChanged;
        _session.FitCompleted += OnFitCompleted;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _session.MeasuredChanged -= OnSessionChanged;
        _session.ModelChanged -= OnSessionChanged;
        _session.GeneratedChanged -= OnSessionChanged;
        _session.FitCompleted -= OnFitCompleted;
        _subscribed = false;
    }

    private void OnSessionChanged(object? sender, EventArgs e) => TryAdvanceFromState();

    private void OnFitCompleted(object? sender, FitOutcome outcome)
    {
        if (!IsActive || !outcome.Succeeded || !double.IsFinite(outcome.Mse)) return;
        var step = CurrentStep;
        if (step is null) return;

        switch (step.Completion)
        {
            case TutorialCompletionKind.FitSucceeded:
                _baselineMse = outcome.Mse;
                _afterMse = outcome.Mse;
                AdvanceTo(StepIndex + 1);
                break;

            case TutorialCompletionKind.FitWithC:
                if (!IsCFitEnabled()) return;
                _afterMse = outcome.Mse;
                _cKeepPath = ImprovedEnough(_baselineMse, outcome.Mse);
                AdvanceTo(StepIndex + 1);
                // If kept, raise baseline for the roughness test after compare/skip.
                break;

            case TutorialCompletionKind.FitWithRoughness:
                if (_session.Model?.RoughnessEnabled != true) return;
                _afterMse = outcome.Mse;
                _roughKeepPath = ImprovedEnough(_baselineMse, outcome.Mse);
                AdvanceTo(StepIndex + 1);
                break;
        }
    }

    private static bool ImprovedEnough(double before, double after)
    {
        if (!double.IsFinite(before) || before <= 0 || !double.IsFinite(after))
            return false;
        return after <= before * (1.0 - TutorialSampleStore.ComplexityImprovementFraction);
    }

    private void TryAdvanceFromState()
    {
        if (_advancing) return;
        var step = CurrentStep;
        if (step is null) return;

        switch (step.Completion)
        {
            case TutorialCompletionKind.FileFlyoutOpened:
                if (_fileFlyoutOpened) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.SampleFileOpened:
                if (IsSampleLoaded()) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.AddLayerFlyoutOpened:
                if (_addFlyoutOpened) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.MaterialLibraryOpened:
                if (_materialLibraryOpened) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.SubstrateAdded:
                if (_session.Model?.Layers?.Any(l => l.IsSubstrate) == true) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.FilmCauchyAdded:
                if (FindCauchyFilm() is { } newFilm)
                {
                    newFilm.Thickness.Fit = false;
                    if (newFilm.Material is CauchyModel cm)
                    {
                        cm.Params.A.Fit = false;
                        cm.Params.B.Fit = false;
                        cm.Params.C.Fit = false;
                    }
                    AdvanceTo(StepIndex + 1);
                }
                break;
            case TutorialCompletionKind.ThicknessFitEnabled:
                if (FindCauchyFilm()?.Thickness.Fit == true) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.CauchyAFitEnabled:
                if (IsAFitEnabled()) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.CauchyBFitEnabled:
                if (IsBFitEnabled()) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.ThicknessNearTarget:
                // Thickness: only vertical (Ψ-peak wavelength) alignment.
                if (TutorialSampleStore.IsPsiPeakWavelengthAligned(_session.MeasuredData, _session.GeneratedData))
                    AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.CauchyANearTarget:
                // A: only horizontal (Ψ-peak amplitude). Vertical drift while scrolling A is expected.
                if (TutorialSampleStore.IsPsiPeakAmplitudeAligned(_session.MeasuredData, _session.GeneratedData))
                    AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.CFitEnabled:
                if (IsCFitEnabled()) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.CFitDisabled:
                if (!IsCFitEnabled()) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.RoughnessToggleOn:
                if (_session.Model?.RoughnessEnabled == true) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.RoughnessDisabled:
                if (_session.Model?.RoughnessEnabled != true) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.ResetInvoked:
                if (_resetInvoked) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.ResetHistoryOpened:
                // Completes via delayed advance after NotifyResetHistoryOpened (glance at the list).
                break;
            case TutorialCompletionKind.NkTabSelected:
                // view-nk uses delayed advance + park; other NkTab steps advance in NotifyNkTabSelected.
                break;
            case TutorialCompletionKind.SpectralTabSelected:
                if (_spectralTabSelected) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.SaveLayerInvoked:
                if (_layerSavedTabulated) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.ProjectSaved:
                if (_projectSaved) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.ModelCleared:
                if (_modelCleared) AdvanceTo(StepIndex + 1);
                break;
            case TutorialCompletionKind.ProjectOpened:
                if (_projectOpened) AdvanceTo(StepIndex + 1);
                break;
        }
    }

    private bool IsSampleLoaded()
        => string.Equals(_session.LastFileName, TutorialSampleStore.TransparentFilmFileName, StringComparison.OrdinalIgnoreCase);

    private LayerModel? FindCauchyFilm()
        => _session.Model?.Layers?.FirstOrDefault(l => !l.IsSubstrate && l.Material is CauchyModel);

    private bool IsAFitEnabled() => FindCauchyFilm()?.Material is CauchyModel c && c.Params.A.Fit;
    private bool IsBFitEnabled() => FindCauchyFilm()?.Material is CauchyModel c && c.Params.B.Fit;
    private bool IsCFitEnabled() => FindCauchyFilm()?.Material is CauchyModel c && c.Params.C.Fit;

    private static string Fmt(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
    private static string FmtPct(double pct)
        => double.IsFinite(pct)
            ? $"{(pct >= 0 ? "↓" : "↑")} {Math.Abs(pct):0.#}%"
            : "—";

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
