using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Services;
using FilmSenseStudio.Tutorial;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FilmSenseStudio.Controls;

/// <summary>
/// Tutorial coach card with a leader line to the highlighted control.
/// Card can be dragged; guide graphics do not capture hits so Analysis / Results stay usable.
/// </summary>
public sealed partial class TutorialCoachHost : UserControl
{
    private readonly TutorialService _tutorials;
    private readonly DispatcherQueueTimer _pollTimer;
    private readonly TutorialNarrator _narrator = new();
    private string? _pendingStartId;
    private string? _shownStepKey;

    // ---- Adaptive narration state: pace tracking + adlib throttles ----
    private DateTime _stepEnteredUtc = DateTime.UtcNow;
    private TutorialStep? _paceStep;                     // step the timing above belongs to
    private bool _struggleShownForStep;                  // struggle tip appeared on the current step
    private int _praiseRotation;
    private int _praiseCooldown;
    private bool _fastModeAnnounced;
    private readonly LiveNarrationComposer _liveComposer = new();
    private System.Threading.CancellationTokenSource? _liveNarrationCts;

    // Silent-step watchdog: if no audio has started a few seconds into a step (any silent
    // failure or race), the narration is re-triggered once.
    private int _playbacksAtStepEntry;
    private bool _narrationRetried;

    // Mid-step situational check-ins (live mode): the narrator watches the actual session state
    // and offers a concrete pointer when the user has been working a while.
    private DateTime _lastCheckInUtc = DateTime.MinValue;
    private int _checkInsThisStep;

    /// <summary>
    /// Compact live-session snapshot for the composer: current Fit Diff, film parameters and
    /// their fit flags, and — on the nudging steps — the actual psi-peak misalignment, so the
    /// narrator can say "come down about twenty nanometers" instead of generic advice.
    /// </summary>
    private string BuildLiveStateSnapshot(TutorialStep step)
    {
        try
        {
            var session = AppServices.Analysis;
            var sb = new System.Text.StringBuilder();

            double mse = session.ComputeCurrentMse();
            if (double.IsFinite(mse)) sb.Append($"Fit Diff {mse:0.###}. ");

            var film = session.Model?.Layers?.FirstOrDefault(
                l => !l.IsSubstrate && l.Material is FilmSenseStudio.Model.CauchyModel);
            if (film?.Material is FilmSenseStudio.Model.CauchyModel cm)
            {
                sb.Append($"Film thickness {film.Thickness.Value:0.#} nm (fit {(film.Thickness.Fit ? "on" : "off")}), ");
                sb.Append($"A {cm.Params.A.Value:0.###} (fit {(cm.Params.A.Fit ? "on" : "off")}), ");
                sb.Append($"B fit {(cm.Params.B.Fit ? "on" : "off")}, C fit {(cm.Params.C.Fit ? "on" : "off")}. ");
            }

            if (step.Id is "scroll-thickness" or "scroll-thickness-refine" or "scroll-a"
                && TutorialSampleStore.TryFindPsiPeak(session.MeasuredData, out double wlM, out double psiM)
                && TutorialSampleStore.TryFindPsiPeak(session.GeneratedData, out double wlG, out double psiG))
            {
                sb.Append($"Psi-peak position: model {wlG:0} nm vs measured {wlM:0} nm (model is {wlG - wlM:+0;-0} nm off). ");
                sb.Append($"Psi-peak amplitude: model {psiG:0.0} vs measured {psiM:0.0} degrees (model is {psiG - psiM:+0.0;-0.0} off). ");
            }

            return sb.ToString().Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// On-the-fly situational coaching: when the user has worked an interactive step for a while
    /// (and the voice is idle), compose one concrete pointer from the live state — which way to
    /// nudge, which control still needs attention. Throttled; at most twice per step.
    /// </summary>
    private void MaybeSituationalCheckIn(TutorialStep step)
    {
        if (!Services.AiSettings.Current.LiveNarrationEnabled) return;
        if (!Services.AiSettings.Current.HasOpenAiKey && !Services.AiSettings.Current.HasAnthropicKey) return;
        if (!_narrator.Enabled || _narrator.IsSpeaking) return;
        if (step.Completion == TutorialCompletionKind.ManualNext) return;   // notes advance on their own
        if (_checkInsThisStep >= 2) return;
        if (_tutorials.TimeOnStep.TotalSeconds < 14) return;
        if ((DateTime.UtcNow - _lastCheckInUtc).TotalSeconds < 14) return;

        _lastCheckInUtc = DateTime.UtcNow;
        _checkInsThisStep++;
        _ = RunCheckInAsync(step);
    }

    private async System.Threading.Tasks.Task RunCheckInAsync(TutorialStep step)
    {
        try
        {
            var def = _tutorials.ActiveTutorial;
            if (def is null) return;

            var ctx = new LiveNarrationContext(
                def.Title, _tutorials.StepIndex + 1, def.Steps.Count, step.Title,
                _tutorials.ResolveBody(step), step.TeachingScript ?? step.Narration ?? step.Body,
                PreviousStepSeconds: 0, PreviousStepStalled: false,
                UserIsFast: false, VoiceWasInterrupted: false,
                ConceptualStep: false,
                LiveState: BuildLiveStateSnapshot(step),
                CheckIn: true);

            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            string? line = await _liveComposer.ComposeAsync(ctx, cts.Token);
            if (string.IsNullOrWhiteSpace(line)) return;
            if (_tutorials.CurrentStep?.Id != step.Id) return;   // user moved on meanwhile
            if (_narrator.IsSpeaking) return;

            _liveComposer.AddSpoken(line);
            await _narrator.SpeakDynamicAsync(line, System.Threading.CancellationToken.None);
        }
        catch
        {
            // Check-ins are opportunistic.
        }
    }

    /// <summary>Lines composed AHEAD of their step (next-step speculation, or step 1 while the
    /// start dialog is up) with audio pre-warmed, so speech starts the moment the step does.</summary>
    private readonly System.Collections.Generic.Dictionary<string, string> _prefetchedLines = new();
    private bool _forceShowCard;
    private bool _userDragged;
    private bool _dragging;
    private bool _highlightArmedNotified;
    private Point _dragPointerStart;
    private double _dragOriginX;
    private double _dragOriginY;

    public TutorialCoachHost()
    {
        InitializeComponent();
        _tutorials = AppServices.Tutorials;

        _pollTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _pollTimer.Interval = TimeSpan.FromMilliseconds(350);
        _pollTimer.Tick += (_, _) =>
        {
            if (DesignPreviewActive)
            {
                UpdateGuideGraphics();
                return;
            }
            if (!_tutorials.IsActive) return;
            _tutorials.PollProgress();
            ApplyCardVisibility();
            if (_tutorials.CurrentStep is { } step)
            {
                ApplyDeferredAction(step);
                MaybeArmHighlight(step);
                MaybeReleasePeakGuides(step);
                MaybeRetrySilentNarration(step);
                MaybeSituationalCheckIn(step);
                MaybeStartSaveLayerDemo(step);
            }
            UpdateGuideGraphics();
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => UpdateGuideGraphics();
    }

    public void RequestStart(string tutorialId)
    {
        _pendingStartId = tutorialId;
        if (IsLoaded)
            _ = StartPendingAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _tutorials.Changed += OnTutorialChanged;
        _tutorials.NarrationActiveProbe = () => _narrator.Enabled && _narrator.IsSpeaking;
        TutorialTargetRegistry.Current.Changed += OnTargetsChanged;
        TutorialBuilderBridge.Changed += OnBuilderBridgeChanged;
        TutorialBuilderBridge.PreviewStepChanged += OnPreviewStepChanged;
        CheckBuilderBridge();
        SyncPreview();
        NarrationToggle.IsChecked = _narrator.Enabled;
        UpdateNarrationIcon();
        _ = StartPendingAsync();
        SyncUi();
        if (_tutorials.IsActive)
            _pollTimer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _pollTimer.Stop();
        _tutorials.Changed -= OnTutorialChanged;
        _tutorials.NarrationActiveProbe = null;
        TutorialTargetRegistry.Current.Changed -= OnTargetsChanged;
        TutorialBuilderBridge.Changed -= OnBuilderBridgeChanged;
        TutorialBuilderBridge.PreviewStepChanged -= OnPreviewStepChanged;
        GuidePopup.IsOpen = false;
        if (_captureActive)
            EndTargetCapture(null);
        _narrator.Stop();
        HideGuide();
        CoachCard.Visibility = Visibility.Collapsed;
    }

    private bool _demoRanForStep;

    /// <summary>Poll-driven safety net: the save-layer showcase (AnalysisPanel opens the REAL
    /// layer menu and highlights "Save layer...") must run whenever its step is active. The normal
    /// step-entry prepare event starts it; if that was missed for any reason (it repeatedly failed
    /// to fire reliably), this re-raises the prepare once. AnalysisPanel guards against a double
    /// start.</summary>
    private void MaybeStartSaveLayerDemo(TutorialStep step)
    {
        if (step.Prepare != TutorialPrepareAction.DemoSaveLayer) return;
        if (_demoRanForStep) return;
        if (_tutorials.TimeOnStep.TotalSeconds < 0.8) return;
        _demoRanForStep = true;
        _tutorials.RequestPrepare();
    }

    private void NarrationToggle_Click(object sender, RoutedEventArgs e)
    {
        _narrator.Enabled = NarrationToggle.IsChecked == true;
        UpdateNarrationIcon();
        if (_narrator.Enabled && _tutorials.CurrentStep is { } step)
        {
            _ = _narrator.SpeakStepAsync(new NarrationRequest(
                _tutorials.ActiveTutorial?.Id, step.Id, step.Narration, step.NarrationShort,
                step.Title, _tutorials.ResolveBody(step), PreferShort: false, AdlibId: null));
        }
    }

    /// <summary>
    /// Speaks a newly entered step, adapted to how the user is actually doing:
    /// completed the last step quickly → a short praise interjection, then the step line;
    /// consistently faster than the voice (quick steps, or narrations repeatedly cut off) →
    /// the condensed script instead of the full one, announced once ("You're quick…").
    /// </summary>
    private void NarrateStepAdaptive(string tutorialId, TutorialStep step)
    {
        var now = DateTime.UtcNow;
        double prevSeconds = (now - _stepEnteredUtc).TotalSeconds;
        var prevStep = _paceStep;
        bool prevStalled = _struggleShownForStep;
        // The voice is never cut when the user works ahead — the current line plays out and the
        // next one queues behind it. Note the early completion so the composed line opens by
        // acknowledging the progress while STILL delivering this step's teaching.
        bool completedEarly = _narrator.IsSpeaking;
        _stepEnteredUtc = now;
        _paceStep = step;
        _struggleShownForStep = false;
        _playbacksAtStepEntry = _narrator.PlaybacksStarted;
        _narrationRetried = false;
        _checkInsThisStep = 0;
        _demoRanForStep = false;

        bool prevInteractive = prevStep is not null
            && prevStep.Completion != TutorialCompletionKind.ManualNext
            && prevStep.Prepare != TutorialPrepareAction.DemoSaveLayer;

        // The narrator LEADS the pacing: only a user who audibly works ahead (repeatedly cutting
        // the voice off) gets compressed lines. Quick click-steps never shorten the teaching, and
        // conceptual steps always deliver their background.
        bool voiceBehind = _narrator.ConsecutiveInterruptions >= 2;
        bool preferShort = voiceBehind && !step.Conceptual;
        bool prevPeakMatch = prevStep?.Id is "scroll-thickness" or "scroll-a" or "scroll-thickness-refine";

        // Interjection: praise a cleanly completed step (throttled), or acknowledge the pace the
        // first time we drop to short narration.
        string? adlib = null;
        if (preferShort && !_fastModeAnnounced)
        {
            _fastModeAnnounced = true;
            adlib = TutorialAdlibs.Fast(_praiseRotation++);
        }
        else if (prevInteractive && !prevPeakMatch && !prevStalled && prevSeconds < 25 && _praiseCooldown <= 0)
        {
            adlib = TutorialAdlibs.Praise(_praiseRotation++);
            _praiseCooldown = 2;   // at most every third step
        }
        else if (_praiseCooldown > 0)
        {
            _praiseCooldown--;
        }

        if (!preferShort) _fastModeAnnounced = false;

        void LaunchNarration()
        {
        var request = new NarrationRequest(
            tutorialId, step.Id, step.Narration, step.NarrationShort,
            step.Title, _tutorials.ResolveBody(step), preferShort, adlib);

        // Live mode: the AI writes this step's line from the real situation (pace, stalls, the
        // fit numbers in the resolved body); clips remain the fallback for failures/timeouts.
        // One OpenAI key covers words + voice; an Anthropic key also works for the words.
        if (Services.AiSettings.Current.LiveNarrationEnabled
            && (Services.AiSettings.Current.HasOpenAiKey || Services.AiSettings.Current.HasAnthropicKey))
        {
            var ctx = new LiveNarrationContext(
                TutorialTitle: _tutorials.ActiveTutorial?.Title ?? "Tutorial",
                StepNumber: _tutorials.StepIndex + 1,
                StepCount: _tutorials.ActiveTutorial?.Steps.Count ?? 0,
                StepTitle: step.Title,
                OnScreenText: _tutorials.ResolveBody(step),
                ReferenceNarration: step.TeachingScript ?? step.Narration ?? step.Body,
                PreviousStepSeconds: prevSeconds,
                PreviousStepStalled: prevStalled,
                UserIsFast: preferShort,
                VoiceWasInterrupted: voiceBehind,
                ConceptualStep: step.Conceptual,
                LiveState: BuildLiveStateSnapshot(step),
                CompletedEarly: completedEarly);

            _liveNarrationCts?.Cancel();
            var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(7));
            _liveNarrationCts = cts;

            // A line prefetched for this step (audio already cached) speaks instantly.
            if (_prefetchedLines.Remove(step.Id, out string? prefetched))
                _ = SpeakComposedAsync(prefetched, cts.Token);
            else
                _ = RunLiveNarrationAsync(ctx, request, cts.Token);
            return;
        }

        _ = _narrator.SpeakStepAsync(request);
        }

        // A matched peak earns an immediate beat: a short "Good.", a breath, and only then the
        // next step's teaching (whose own guide lines appear when that narration lands).
        if (prevPeakMatch)
        {
            _ = SpeakGoodThenAsync(LaunchNarration);
            return;
        }
        LaunchNarration();
    }

    /// <summary>Compose-then-speak; any failure or timeout falls back to the pre-recorded path.</summary>
    private async System.Threading.Tasks.Task RunLiveNarrationAsync(
        LiveNarrationContext ctx, NarrationRequest fallback, System.Threading.CancellationToken ct)
    {
        string? line = null;
        try
        {
            line = await _liveComposer.ComposeAsync(ctx, ct);
        }
        catch
        {
            // Fall through to the canned narration.
        }

        if (ct.IsCancellationRequested) return;   // user already moved on

        if (!string.IsNullOrWhiteSpace(line))
        {
            await SpeakComposedAsync(line, ct);
        }
        else
        {
            await _narrator.SpeakStepAsync(fallback);
            _ = PrefetchNextLineAsync();
        }
    }

    private async System.Threading.Tasks.Task SpeakComposedAsync(string line, System.Threading.CancellationToken ct)
    {
        _liveComposer.AddSpoken(line);
        await _narrator.SpeakDynamicAsync(line, ct);
        _ = PrefetchNextLineAsync();
    }

    /// <summary>
    /// Speculatively composes (and pre-synthesizes) the NEXT step's line while the current one
    /// plays, with a neutral predicted context. Steps whose text depends on live fit numbers are
    /// never prefetched. This is what removes the compose+synthesis delay between steps.
    /// </summary>
    private async System.Threading.Tasks.Task PrefetchNextLineAsync()
    {
        try
        {
            if (!Services.AiSettings.Current.LiveNarrationEnabled) return;
            if (!Services.AiSettings.Current.HasOpenAiKey && !Services.AiSettings.Current.HasAnthropicKey) return;

            var tut = _tutorials.ActiveTutorial;
            int idx = _tutorials.StepIndex;
            if (tut is null || idx < 0 || idx + 1 >= tut.Steps.Count) return;

            var next = tut.Steps[idx + 1];
            if (next.ShowFitDiffComparison) return;   // needs numbers that only exist later
            if (_prefetchedLines.ContainsKey(next.Id)) return;

            var ctx = new LiveNarrationContext(
                TutorialTitle: tut.Title,
                StepNumber: idx + 2,
                StepCount: tut.Steps.Count,
                StepTitle: next.Title,
                OnScreenText: _tutorials.ResolveBody(next),
                ReferenceNarration: next.TeachingScript ?? next.Narration ?? next.Body,
                PreviousStepSeconds: 10,
                PreviousStepStalled: false,
                UserIsFast: false,
                VoiceWasInterrupted: false,
                ConceptualStep: next.Conceptual);

            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(12));
            string? line = await _liveComposer.ComposeAsync(ctx, cts.Token);
            if (string.IsNullOrWhiteSpace(line)) return;
            if (_tutorials.StepIndex != idx) return;   // user already advanced past the prediction

            _prefetchedLines[next.Id] = line;
            await _narrator.PrewarmAsync(line);
        }
        catch
        {
            // Prefetch is pure opportunism — failures just mean the normal path runs.
        }
    }

    /// <summary>
    /// Silent-step watchdog: narration is fire-and-forget across compose, fetch and playback —
    /// if none of it produced audio a few seconds into a step (whatever race or failure ate it),
    /// re-trigger the narration once rather than leaving the step mute.
    /// </summary>
    private void MaybeRetrySilentNarration(TutorialStep step)
    {
        if (_narrationRetried || !_narrator.Enabled) return;
        if (_tutorials.TimeOnStep.TotalSeconds < 3.0) return;
        if (_narrator.IsSpeaking || _narrator.HasQueuedSpeech) return;   // playing or waiting its turn
        if (_narrator.PlaybacksStarted != _playbacksAtStepEntry) return;

        _narrationRetried = true;
        var def = _tutorials.ActiveTutorial;
        if (def is null) return;

        var request = new NarrationRequest(
            def.Id, step.Id, step.Narration, step.NarrationShort,
            step.Title, _tutorials.ResolveBody(step), PreferShort: false, AdlibId: null);

        if (Services.AiSettings.Current.LiveNarrationEnabled
            && (Services.AiSettings.Current.HasOpenAiKey || Services.AiSettings.Current.HasAnthropicKey))
        {
            var ctx = new LiveNarrationContext(
                def.Title, _tutorials.StepIndex + 1, def.Steps.Count, step.Title,
                _tutorials.ResolveBody(step), step.TeachingScript ?? step.Narration ?? step.Body,
                PreviousStepSeconds: 10, PreviousStepStalled: false,
                UserIsFast: false, VoiceWasInterrupted: false,
                ConceptualStep: step.Conceptual,
                LiveState: BuildLiveStateSnapshot(step));

            _liveNarrationCts?.Cancel();
            var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(7));
            _liveNarrationCts = cts;
            _ = RunLiveNarrationAsync(ctx, request, cts.Token);
        }
        else
        {
            _ = _narrator.SpeakStepAsync(request);
        }
    }

    private async System.Threading.Tasks.Task SpeakGoodThenAsync(Action launch)
    {
        try
        {
            await _narrator.SpeakDynamicAsync("Good.");
        }
        catch
        {
            // Voice unavailable — go straight to the step line.
        }
        await System.Threading.Tasks.Task.Delay(1500);
        launch();
    }

    /// <summary>Composes and pre-warms the FIRST step's line while the start dialog is on screen,
    /// so the tutorial begins speaking immediately instead of seconds in.</summary>
    private async System.Threading.Tasks.Task PrefetchFirstStepAsync(string tutorialId)
    {
        try
        {
            if (!Services.AiSettings.Current.LiveNarrationEnabled) return;
            if (!Services.AiSettings.Current.HasOpenAiKey && !Services.AiSettings.Current.HasAnthropicKey) return;

            var def = TutorialRegistry.Find(tutorialId);
            if (def is null || def.Steps.Count == 0) return;
            var first = def.Steps[0];
            if (_prefetchedLines.ContainsKey(first.Id)) return;

            var ctx = new LiveNarrationContext(
                TutorialTitle: def.Title,
                StepNumber: 1,
                StepCount: def.Steps.Count,
                StepTitle: first.Title,
                OnScreenText: first.Body,
                ReferenceNarration: first.Narration ?? first.Body,
                PreviousStepSeconds: 0,
                PreviousStepStalled: false,
                UserIsFast: false,
                VoiceWasInterrupted: false);

            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(12));
            string? line = await _liveComposer.ComposeAsync(ctx, cts.Token);
            if (string.IsNullOrWhiteSpace(line)) return;

            _prefetchedLines[first.Id] = line;
            await _narrator.PrewarmAsync(line);
        }
        catch
        {
            // Best effort.
        }
    }

    private void UpdateNarrationIcon()
        => NarrationIcon.Glyph = _narrator.Enabled ? "\uE767" : "\uE74F";   // Volume / Mute

    private async System.Threading.Tasks.Task StartPendingAsync()
    {
        if (string.IsNullOrEmpty(_pendingStartId)) return;
        string id = _pendingStartId;
        _pendingStartId = null;
        try
        {
            // Head start: compose + pre-synthesize the first step's line while the user reads
            // the confirmation, so narration begins the instant the tutorial does.
            _ = PrefetchFirstStepAsync(id);

            var confirm = new ContentDialog
            {
                Title = "Start tutorial?",
                Content = "The analysis model will be cleared so the walkthrough can start clean. "
                        + "Loaded measurement data is kept until you open the sample file from Examples.",
                PrimaryButtonText = "Start",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                return;

            await _tutorials.StartAsync(id);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Tutorial start failed: {ex}");
            try
            {
                await new ContentDialog
                {
                    Title = "Tutorial could not start",
                    Content = ex.Message,
                    CloseButtonText = "OK",
                    XamlRoot = XamlRoot,
                }.ShowAsync();
            }
            catch
            {
                // Ignore secondary dialog failures.
            }
        }
    }

    private void OnTutorialChanged(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(SyncUi);

    private void OnTargetsChanged(object? sender, EventArgs e)
    {
        if (_tutorials.IsActive)
            DispatcherQueue.TryEnqueue(SyncUi);
    }

    private void SyncUi()
    {
        if (!_tutorials.IsActive || _tutorials.CurrentStep is null || _tutorials.ActiveTutorial is null)
        {
            _pollTimer.Stop();
            _narrator.Stop();
            _liveNarrationCts?.Cancel();
            _liveComposer.Reset();
            CoachCard.Visibility = Visibility.Collapsed;
            HiddenWorkChip.Visibility = Visibility.Collapsed;
            HideGuide();
            if (TutorialBuilderBridge.PreviewStep is not null)
                DispatcherQueue.TryEnqueue(SyncPreview);
            _shownStepKey = null;
            _forceShowCard = false;
            _userDragged = false;
            _highlightArmedNotified = false;
            return;
        }

        _pollTimer.Start();
        var def = _tutorials.ActiveTutorial;
        var step = _tutorials.CurrentStep;
        int stepNum = _tutorials.StepIndex + 1;
        int total = def.Steps.Count;

        string key = $"{def.Id}:{step.Id}:{step.TargetId}";
        bool newStep = key != _shownStepKey;
        if (newStep)
        {
            _forceShowCard = false;
            _userDragged = false;
            _highlightArmedNotified = false;
            _shownStepKey = key;
            ApplyCardPlacement(step);
            NarrateStepAdaptive(def.Id, step);
        }

        CoachBarTitle.Text = def.Title;
        CoachBarProgress.Text = $"{stepNum} / {total}";
        StepTitle.Text = step.Title;
        StepBody.Text = _tutorials.ResolveBody(step);
        HiddenWorkText.Text = !string.IsNullOrWhiteSpace(_tutorials.ActiveStruggleTip)
            ? _tutorials.ActiveStruggleTip!
            : (string.IsNullOrWhiteSpace(step.Title) ? "Match the lines…" : step.Title);

        NextButton.Visibility = step.ShowNextButton ? Visibility.Visible : Visibility.Collapsed;
        SkipButton.Visibility = step.AllowSkip ? Visibility.Visible : Visibility.Collapsed;

        ApplyIllustrations(step);

        bool hasTip = !string.IsNullOrWhiteSpace(_tutorials.ActiveStruggleTip)
                      && !_tutorials.HideCardForWorking;
        StruggleTipBar.Visibility = hasTip ? Visibility.Visible : Visibility.Collapsed;
        StruggleTipText.Text = _tutorials.ActiveStruggleTip ?? string.Empty;

        // Track the stall for pace/praise logic only — the struggle tip stays visual (spoken
        // encouragement was removed by request; the narrator stays matter-of-fact).
        if (!string.IsNullOrWhiteSpace(_tutorials.ActiveStruggleTip))
            _struggleShownForStep = true;

        ApplyDeferredAction(step);
        ApplyCardVisibility();
        MaybeArmHighlight(step);

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateGuideGraphics);
    }

    /// <summary>The peak-match guide lines appear once this step's narration has finished
    /// introducing them (immediately when narration is muted; 25s hard cap).</summary>
    private void MaybeReleasePeakGuides(TutorialStep step)
    {
        if (step.Id is not ("scroll-thickness" or "scroll-thickness-refine" or "scroll-a")) return;
        bool narrationDone = !_narrator.Enabled
            || (_narrator.PlaybacksStarted > _playbacksAtStepEntry
                && !_narrator.IsSpeaking
                && !_narrator.HasQueuedSpeech);
        if (!narrationDone && _tutorials.TimeOnStep.TotalSeconds < 25) return;
        _tutorials.ReleasePeakGuides();
    }

    private bool IsHighlightArmed(TutorialStep step)
    {
        if (string.IsNullOrEmpty(step.TargetId)) return false;
        if (step.HighlightDelaySeconds is not double delay || delay <= 0) return true;

        // Narrative-led timing: the action prompt arms the moment this step's narration finishes
        // (the fixed delay only remains as a cap, and as the fallback when narration is muted).
        if (_narrator.Enabled
            && _narrator.PlaybacksStarted > _playbacksAtStepEntry
            && !_narrator.IsSpeaking
            && _tutorials.TimeOnStep.TotalSeconds >= 1.0)
            return true;

        return _tutorials.TimeOnStep.TotalSeconds >= delay;
    }

    private void MaybeArmHighlight(TutorialStep step)
    {
        if (_highlightArmedNotified || !IsHighlightArmed(step)) return;
        _highlightArmedNotified = true;

        var targetEl = TutorialTargetRegistry.Current.Resolve(step.TargetId);
        targetEl?.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = true,
            VerticalAlignmentRatio = 0.55,
        });
    }

    private void ApplyDeferredAction(TutorialStep step)
    {
        if (string.IsNullOrWhiteSpace(step.DeferredActionText))
        {
            DeferredActionBar.Visibility = Visibility.Collapsed;
            return;
        }

        DeferredActionTextBlock.Text = step.DeferredActionText;
        DeferredActionBar.Visibility = IsHighlightArmed(step) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows the step's illustration panel (shared by the live tutorial and the
    /// builder's step preview).</summary>
    private void ApplyIllustrations(TutorialStep step)
    {
        bool showScroll = step.Illustration == TutorialIllustration.MouseScroll;
        ScrollIllustration.Visibility = showScroll ? Visibility.Visible : Visibility.Collapsed;
        if (showScroll)
        {
            bool fine = step.Id is "scroll-a" or "scroll-thickness-refine";
            ScrollCtrlShiftBadge.Visibility = fine ? Visibility.Visible : Visibility.Collapsed;
            ScrollCaptionText.Text = fine
                ? "Hold Ctrl+Shift while scrolling (or ↑↓) for fine steps"
                : "Shift+scroll (or ↑↓) · Ctrl+Shift = slow";
        }

        bool showDispersion = step.Illustration == TutorialIllustration.DispersionCurve;
        DispersionIllustration.Visibility = showDispersion ? Visibility.Visible : Visibility.Collapsed;
        if (showDispersion)
            ApplyDispersionCurves(step.CauchyHighlight);

        bool showFitRow = step.Illustration == TutorialIllustration.FitFlagCheckbox;
        FitFlagIllustration.Visibility = showFitRow ? Visibility.Visible : Visibility.Collapsed;
        if (showFitRow)
        {
            FitRowNameText.Text = string.IsNullOrWhiteSpace(step.FitRowLabel) ? "A" : step.FitRowLabel;
        }

        FilmOnSiliconIllustration.Visibility = step.Illustration == TutorialIllustration.FilmOnSilicon
            ? Visibility.Visible : Visibility.Collapsed;

        // Equation with the three-curve figure is redundant — only show it when asked for explicitly,
        // or when another illustration (e.g. Fit row) pairs with a Cauchy term highlight.
        bool showCauchy = step.Illustration == TutorialIllustration.CauchyEquation
                          || (step.CauchyHighlight != TutorialCauchyHighlight.None && !showDispersion);
        CauchyEquationIllustration.Visibility = showCauchy ? Visibility.Visible : Visibility.Collapsed;
        if (showCauchy)
            ApplyCauchyHighlight(step.CauchyHighlight);

        RightClickIllustration.Visibility = step.Illustration == TutorialIllustration.MouseRightClick
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyCardPlacement(TutorialStep step)
    {
        if (step.CardPosX is { } fx && step.CardPosY is { } fy)
        {
            // Authored (builder-dragged) position: applied as soon as the card has a size.
            _pendingCardFx = fx;
            _pendingCardFy = fy;
            return;
        }

        bool clearGraphs = step.Placement is TutorialCardPlacement.ClearOfGraphs
            or TutorialCardPlacement.HideWhileWorking
            || step.TargetId is TutorialTargetIds.ResultsPanel
                or TutorialTargetIds.GraphsNkTab
                or TutorialTargetIds.GraphsSpectralTab
                or TutorialTargetIds.GraphsNkPlot
            || _tutorials.PeakGuideKind != TutorialPeakGuideKind.None;

        if (clearGraphs || step.Placement == TutorialCardPlacement.LeftClearAnalysis)
        {
            // Park over / near Analysis so Graphs stay free. Drag to reposition anytime.
            CardOffset.X = -Math.Min(280, ActualWidth * 0.28);
            CardOffset.Y = clearGraphs ? -40 : -20;
        }
        else
        {
            // Default too: park toward the Analysis side — cards should essentially never sit
            // on top of the graphs.
            CardOffset.X = -Math.Min(280, ActualWidth * 0.28);
            CardOffset.Y = -20;
        }
    }

    private void ApplyCardVisibility()
    {
        var step = _tutorials.CurrentStep;
        if (step is null)
        {
            CoachCard.Visibility = Visibility.Collapsed;
            HiddenWorkChip.Visibility = Visibility.Collapsed;
            return;
        }

        // Scroll: hide card. Arrows: keep card but park it aside (ApplyCardPlacement).
        bool hideWorking = step.Placement == TutorialCardPlacement.HideWhileWorking
            && !_forceShowCard
            && _tutorials.HideCardForWorking
            && !_tutorials.ParkCardForArrows;

        if (_tutorials.ParkCardForArrows
            && step.Placement is TutorialCardPlacement.HideWhileWorking or TutorialCardPlacement.ClearOfGraphs)
        {
            CardOffset.X = -Math.Min(320, ActualWidth * 0.36);
            CardOffset.Y = Math.Min(120, ActualHeight * 0.22);
        }

        CoachCard.Visibility = hideWorking ? Visibility.Collapsed : Visibility.Visible;
        HiddenWorkChip.Visibility = hideWorking ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowCard_Click(object sender, RoutedEventArgs e)
    {
        _forceShowCard = true;
        ApplyCardVisibility();
    }

    private void ApplyCauchyHighlight(TutorialCauchyHighlight highlight)
    {
        // Coach card is light — use dark ink so A/B/C stay readable (not near-white on gray).
        Color accent = Color.FromArgb(255, 220, 50, 40);
        Color dim = Color.FromArgb(255, 110, 110, 110);
        Color normal = Color.FromArgb(255, 28, 28, 28);

        void Style(Run run, bool emph)
        {
            run.Foreground = new SolidColorBrush(emph ? accent : (highlight == TutorialCauchyHighlight.None ? normal : dim));
            run.FontWeight = emph ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;
            run.FontSize = emph ? 20 : 17;
        }

        Style(CauchyTermA, highlight == TutorialCauchyHighlight.A);
        Style(CauchyTermB, highlight == TutorialCauchyHighlight.B);
        Style(CauchyTermC, highlight == TutorialCauchyHighlight.C);

        CauchyEquationCaption.Text = highlight switch
        {
            TutorialCauchyHighlight.A => "A — refractive-index offset (baseline level).",
            TutorialCauchyHighlight.B => "B — dispersion coefficient (normal: n decreases with λ).",
            TutorialCauchyHighlight.C => "C — higher-order term; strongest influence in the UV.",
            _ => "Empirical model for the refractive index of transparent dielectrics.",
        };
    }

    /// <summary>
    /// Three Cauchy curves: flat A (1.7,0,0), +B (…,0.01,0) rising in UV, +C (…,0.001) stronger UV.
    /// </summary>
    private void ApplyDispersionCurves(TutorialCauchyHighlight highlight)
    {
        // Plot area inside the drawn X/Y axes (see DispersionAxis* in XAML).
        const double padL = 40, padR = 16, padT = 12, padB = 32;
        const double width = 280, height = 140;
        double plotW = width - padL - padR;
        double plotH = height - padT - padB;
        const double lam0 = 0.35, lam1 = 1.0; // μm
        const double nMin = 1.695, nMax = 1.97;

        double axisX0 = padL - 4;
        double axisY0 = padT - 4;
        double axisX1 = padL + plotW + 4;
        double axisY1 = padT + plotH + 2;
        DispersionAxisY.X1 = axisX0;
        DispersionAxisY.Y1 = axisY0;
        DispersionAxisY.X2 = axisX0;
        DispersionAxisY.Y2 = axisY1;
        DispersionAxisX.X1 = axisX0;
        DispersionAxisX.Y1 = axisY1;
        DispersionAxisX.X2 = axisX1;
        DispersionAxisX.Y2 = axisY1;

        static double N(double lamUm, double a, double b, double c)
        {
            double l2 = lamUm * lamUm;
            return a + b / l2 + c / (l2 * l2);
        }

        PointCollection Pts(double a, double b, double c)
        {
            var pts = new PointCollection();
            const int steps = 48;
            for (int i = 0; i <= steps; i++)
            {
                double t = i / (double)steps;
                double lam = lam0 + t * (lam1 - lam0);
                double n = N(lam, a, b, c);
                double x = padL + t * plotW;
                double y = padT + (nMax - n) / (nMax - nMin) * plotH;
                pts.Add(new Point(x, y));
            }
            return pts;
        }

        DispersionCurveA.Points = Pts(1.7, 0, 0);
        DispersionCurveB.Points = Pts(1.7, 0.01, 0);
        DispersionCurveC.Points = Pts(1.7, 0.01, 0.001);

        Color accent = Color.FromArgb(255, 255, 90, 82);
        Color mid = Color.FromArgb(255, 58, 123, 213);
        Color dim = Color.FromArgb(255, 170, 170, 170);

        void StyleCurve(Polyline line, TextBlock label, bool emph, Color emphColor)
        {
            line.Stroke = new SolidColorBrush(emph ? emphColor : dim);
            line.StrokeThickness = emph ? 3.0 : 1.5;
            line.Opacity = emph || highlight == TutorialCauchyHighlight.None ? 1.0 : 0.45;
            label.Foreground = new SolidColorBrush(emph ? emphColor : dim);
            label.FontWeight = emph ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;
            label.Opacity = emph || highlight == TutorialCauchyHighlight.None ? 1.0 : 0.55;
        }

        bool all = highlight == TutorialCauchyHighlight.None;
        StyleCurve(DispersionCurveA, DispersionLabelA, all || highlight == TutorialCauchyHighlight.A, mid);
        StyleCurve(DispersionCurveB, DispersionLabelB, all || highlight == TutorialCauchyHighlight.B, accent);
        StyleCurve(DispersionCurveC, DispersionLabelC, all || highlight == TutorialCauchyHighlight.C, accent);

        // Labels on the left (UV) end of each curve so A/B/C stay equally readable.
        const double labelX = 42;
        Canvas.SetLeft(DispersionLabelA, labelX);
        Canvas.SetTop(DispersionLabelA, padT + (nMax - 1.7) / (nMax - nMin) * plotH - 14);
        Canvas.SetLeft(DispersionLabelB, labelX);
        Canvas.SetTop(DispersionLabelB, padT + (nMax - N(lam0, 1.7, 0.01, 0)) / (nMax - nMin) * plotH - 4);
        Canvas.SetLeft(DispersionLabelC, labelX);
        Canvas.SetTop(DispersionLabelC, padT + (nMax - N(lam0, 1.7, 0.01, 0.001)) / (nMax - nMin) * plotH - 14);

        DispersionCaption.Text = highlight switch
        {
            TutorialCauchyHighlight.A => "A = 1.7, B = 0, C = 0 — flat baseline index.",
            TutorialCauchyHighlight.B => "A = 1.7, B = 0.01, C = 0 — B raises n in the UV.",
            TutorialCauchyHighlight.C => "A = 1.7, B = 0.01, C = 0.001 — C adds extra UV curvature.",
            _ => "A (flat) · +B (UV rise) · +C (stronger UV). n(λ) = A + B/λ² + C/λ⁴",
        };
    }

    private void CoachDrag_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (CoachCard.Visibility != Visibility.Visible) return;
        _dragging = true;
        _userDragged = true;
        _dragPointerStart = e.GetCurrentPoint(Root).Position;
        _dragOriginX = CardOffset.X;
        _dragOriginY = CardOffset.Y;
        CoachDragHandle.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void CoachDrag_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetCurrentPoint(Root).Position;
        CardOffset.X = _dragOriginX + (p.X - _dragPointerStart.X);
        CardOffset.Y = _dragOriginY + (p.Y - _dragPointerStart.Y);
        ClampCardOnScreen();
        UpdateGuideGraphics();
        e.Handled = true;
    }

    private void CoachDrag_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        CoachDragHandle.ReleasePointerCapture(e.Pointer);
        ClampCardOnScreen();
        if (DesignPreviewActive)
            ReportCardFraction();
        e.Handled = true;
    }

    private void CoachDrag_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
    }

    private void UpdateGuideGraphics()
    {
        bool preview = DesignPreviewActive;
        if ((!_tutorials.IsActive && !preview) || ActualWidth < 8 || ActualHeight < 8)
        {
            HideGuide();
            return;
        }

        if (CoachCard.Visibility == Visibility.Visible)
        {
            if (_pendingCardFx is { } pfx && _pendingCardFy is { } pfy && TryApplyCardFraction(pfx, pfy))
            {
                _pendingCardFx = null;
                _pendingCardFy = null;
            }
            ClampCardOnScreen();
        }

        var step = preview ? TutorialBuilderBridge.PreviewStep : _tutorials.CurrentStep;
        if (step is null || (!preview && !IsHighlightArmed(step)))
        {
            HideGuide();
            return;
        }

        var target = TutorialTargetRegistry.Current.Resolve(step.TargetId);
        if (target is null || target.ActualWidth < 1 || target.ActualHeight < 1 || !target.IsLoaded)
        {
            HideGuide();
            return;
        }

        GeneralTransform toRoot;
        try
        {
            toRoot = target.TransformToVisual(Root);
        }
        catch
        {
            HideGuide();
            return;
        }

        Rect tb = toRoot.TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
        if (double.IsNaN(tb.X) || double.IsNaN(tb.Y) || tb.Width < 1 || tb.Height < 1)
        {
            HideGuide();
            return;
        }
        Rect rawTb = tb;
        _lastRawTargetBounds = tb;

        // ToggleSwitch: header above the track — aim at the switch thumb, not empty space to its right.
        if (target is ToggleSwitch && tb.Height > 28)
        {
            double switchH = Math.Min(34, tb.Height * 0.48);
            double switchW = Math.Min(44, Math.Max(28, tb.Width * 0.35));
            tb = new Rect(tb.X + 4, tb.Bottom - switchH, switchW, switchH);
        }

        // CheckBox: aim at the box glyph on the left (not the Content label).
        if (target is CheckBox && tb.Width > 36)
            tb = new Rect(tb.X, tb.Y + Math.Max(0, (tb.Height - 22) / 2), Math.Min(22, tb.Width), Math.Min(22, tb.Height));

        // NumberBox: aim at the editable value area (slightly left of center / spin buttons).
        if (target is NumberBox && tb.Width > 48)
            tb = new Rect(tb.X + 4, tb.Y + 2, Math.Min(tb.Width * 0.62, tb.Width - 8), Math.Max(22, tb.Height - 4));

        // Authored highlight box: corner fractions of the target's own bounds (may extend past
        // them to cover a neighboring label/row) — replaces the automatic box AND what the arrow
        // aims at, and scales with the control.
        var hb = _previewHighlightOverride
            ?? (step.HighlightX0 is { } sx0 && step.HighlightY0 is { } sy0
                && step.HighlightX1 is { } sx1 && step.HighlightY1 is { } sy1
                    ? (sx0, sy0, sx1, sy1)
                    : ((double, double, double, double)?)null)
            ?? HighlightOverrideStore.Get(step.TargetId);
        bool customBox = hb is not null;
        if (hb is { } box)
        {
            tb = new Rect(
                rawTb.X + box.Item1 * rawTb.Width,
                rawTb.Y + box.Item2 * rawTb.Height,
                Math.Max(8, (box.Item3 - box.Item1) * rawTb.Width),
                Math.Max(8, (box.Item4 - box.Item2) * rawTb.Height));
        }

        double pad = customBox ? 0 : 5;
        double hx = Math.Max(0, tb.X - pad);
        double hy = Math.Max(0, tb.Y - pad);
        double hw = Math.Min(ActualWidth - hx, tb.Width + pad * 2);
        double hh = Math.Min(ActualHeight - hy, tb.Height + pad * 2);
        Canvas.SetLeft(TargetHighlight, hx);
        Canvas.SetTop(TargetHighlight, hy);
        TargetHighlight.Width = Math.Max(8, hw);
        TargetHighlight.Height = Math.Max(8, hh);
        TargetHighlight.Visibility = Visibility.Visible;
        _lastHighlightRect = new Rect(hx, hy, TargetHighlight.Width, TargetHighlight.Height);
        EnsureGuideOnTop();

        Point targetCenter = new(tb.X + tb.Width / 2, tb.Y + tb.Height / 2);

        Rect cardBounds;
        if (CoachCard.Visibility == Visibility.Visible && CoachCard.ActualWidth > 1)
        {
            try
            {
                cardBounds = CoachCard.TransformToVisual(Root)
                    .TransformBounds(new Rect(0, 0, CoachCard.ActualWidth, CoachCard.ActualHeight));
            }
            catch
            {
                LeaderPath.Visibility = Visibility.Collapsed;
                ArrowHead.Visibility = Visibility.Collapsed;
                return;
            }
        }
        else
        {
            // No visible card — an arrow from nowhere is just noise. The highlight alone marks
            // the target until the card is back.
            LeaderPath.Visibility = Visibility.Collapsed;
            ArrowHead.Visibility = Visibility.Collapsed;
            return;
        }

        Point cardPt = ClosestPointOnRect(cardBounds, targetCenter);

        double? anchorFx = _previewAnchorOverride?.X ?? step.ArrowAnchorX;
        double? anchorFy = _previewAnchorOverride?.Y ?? step.ArrowAnchorY;

        Point end;
        Vector2 dir;
        if (anchorFx is { } afx && anchorFy is { } afy)
        {
            // Authored anchor: a fraction WITHIN the target's own bounds, so the tip stays
            // locked to the control across window sizes and layout shifts.
            end = new Point(rawTb.X + afx * rawTb.Width, rawTb.Y + afy * rawTb.Height);
            dir = Normalize(new Vector2(end.X - cardPt.X, end.Y - cardPt.Y));
            if (dir.LengthSquared < 1e-6)
                dir = new Vector2(0, 1);
        }
        else
        {
            // The arrow ends AT the control itself: its tip touches the target's nearest edge and
            // points just inside it (the value box / button / switch), never at the middle of the
            // red highlight — on wide targets that read as pointing at empty space.
            Point entry = ClosestPointOnRect(tb, cardPt);
            dir = Normalize(new Vector2(entry.X - cardPt.X, entry.Y - cardPt.Y));
            if (dir.LengthSquared < 1e-6)
            {
                // Card sits on top of the target — aim from the card centre instead.
                Point cardCenter = new(cardBounds.X + cardBounds.Width / 2, cardBounds.Y + cardBounds.Height / 2);
                dir = Normalize(new Vector2(targetCenter.X - cardCenter.X, targetCenter.Y - cardCenter.Y));
                if (dir.LengthSquared < 1e-6)
                {
                    LeaderPath.Visibility = Visibility.Collapsed;
                    ArrowHead.Visibility = Visibility.Collapsed;
                    return;
                }
            }
            end = new Point(entry.X + dir.X * 5, entry.Y + dir.Y * 5);
        }
        Point mid = new((cardPt.X + end.X) / 2, (cardPt.Y + end.Y) / 2);
        Point ctrl = new(mid.X - dir.Y * 28, mid.Y + dir.X * 28);

        var geo = new PathGeometry();
        var fig = new PathFigure { StartPoint = cardPt, IsFilled = false };
        fig.Segments.Add(new QuadraticBezierSegment { Point1 = ctrl, Point2 = end });
        geo.Figures.Add(fig);
        LeaderPath.Data = geo;
        LeaderPath.Visibility = Visibility.Visible;

        ArrowHead.Data = BuildArrowHead(end, dir);
        ArrowHead.Visibility = Visibility.Visible;
        EnsureGuideOnTop();

        if (preview)
        {
            Canvas.SetLeft(ArrowGrip, end.X - ArrowGrip.Width / 2);
            Canvas.SetTop(ArrowGrip, end.Y - ArrowGrip.Height / 2);
            Canvas.SetLeft(HighlightGripTL, _lastHighlightRect.X - HighlightGripTL.Width / 2);
            Canvas.SetTop(HighlightGripTL, _lastHighlightRect.Y - HighlightGripTL.Height / 2);
            Canvas.SetLeft(HighlightGripBR, _lastHighlightRect.Right - HighlightGripBR.Width / 2);
            Canvas.SetTop(HighlightGripBR, _lastHighlightRect.Bottom - HighlightGripBR.Height / 2);
            PreviewEditCanvas.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewEditCanvas.Visibility = Visibility.Collapsed;
        }
    }

    private void ClampCardOnScreen()
    {
        if (CoachCard.ActualWidth < 1 || CoachCard.ActualHeight < 1) return;

        const double margin = 16;
        double hostW = ActualWidth;
        double hostH = ActualHeight;
        if (hostW < 40 || hostH < 40) return;

        double cardW = CoachCard.ActualWidth;
        double cardH = CoachCard.ActualHeight;
        double left = (hostW - cardW) / 2 + CardOffset.X;
        double top = (hostH - cardH) / 2 + CardOffset.Y;
        double maxLeft = hostW - cardW - margin;
        double maxTop = hostH - cardH - margin;
        double clampedLeft = Math.Clamp(left, margin, Math.Max(margin, maxLeft));
        double clampedTop = Math.Clamp(top, margin, Math.Max(margin, maxTop));

        CardOffset.X += clampedLeft - left;
        CardOffset.Y += clampedTop - top;
    }

    private void HideGuide()
    {
        if (GuidePopup.IsOpen) GuidePopup.IsOpen = false;
        _knownGuidePopups.Clear();
        PreviewEditCanvas.Visibility = Visibility.Collapsed;
        TargetHighlight.Visibility = Visibility.Collapsed;
        LeaderPath.Visibility = Visibility.Collapsed;
        ArrowHead.Visibility = Visibility.Collapsed;
    }

    private static Point ClosestPointOnRect(Rect r, Point p)
    {
        double x = Math.Clamp(p.X, r.X, r.X + r.Width);
        double y = Math.Clamp(p.Y, r.Y, r.Y + r.Height);
        if (p.X > r.X && p.X < r.X + r.Width && p.Y > r.Y && p.Y < r.Y + r.Height)
        {
            double dl = p.X - r.X;
            double dr = r.X + r.Width - p.X;
            double dt = p.Y - r.Y;
            double db = r.Y + r.Height - p.Y;
            double m = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
            if (m == dl) return new Point(r.X, p.Y);
            if (m == dr) return new Point(r.X + r.Width, p.Y);
            if (m == dt) return new Point(p.X, r.Y);
            return new Point(p.X, r.Y + r.Height);
        }
        return new Point(x, y);
    }

    private static Geometry BuildArrowHead(Point tip, Vector2 dir)
    {
        var d = Normalize(dir);
        var n = new Vector2(-d.Y, d.X);
        Point baseL = new(tip.X - d.X * 12 + n.X * 6, tip.Y - d.Y * 12 + n.Y * 6);
        Point baseR = new(tip.X - d.X * 12 - n.X * 6, tip.Y - d.Y * 12 - n.Y * 6);

        var geo = new PathGeometry();
        var fig = new PathFigure { StartPoint = tip, IsFilled = true, IsClosed = true };
        fig.Segments.Add(new LineSegment { Point = baseL });
        fig.Segments.Add(new LineSegment { Point = baseR });
        geo.Figures.Add(fig);
        return geo;
    }

    private static Vector2 Normalize(Vector2 v)
    {
        double len = Math.Sqrt(v.LengthSquared);
        if (len < 1e-9) return new Vector2(0, 0);
        return new Vector2(v.X / len, v.Y / len);
    }

    private readonly struct Vector2
    {
        public readonly double X;
        public readonly double Y;
        public Vector2(double x, double y) { X = x; Y = y; }
        public double LengthSquared => X * X + Y * Y;
    }

    private void Next_Click(object sender, RoutedEventArgs e) => _tutorials.Next();
    private void Skip_Click(object sender, RoutedEventArgs e) => _tutorials.SkipStep();
    private void Exit_Click(object sender, RoutedEventArgs e) => _tutorials.Exit();

    // ================================================================
    // Tutorial Builder support: capture mode (hover highlights every
    // registered target; click one to send its id to the builder) and
    // run-from-step previews (no confirmation dialog).
    // ================================================================

    private bool _captureActive;
    private int _captureHoverIndex = -1;
    private readonly System.Collections.Generic.List<Rect> _captureBounds = new();
    private readonly System.Collections.Generic.List<string> _captureIds = new();
    private readonly System.Collections.Generic.List<Rectangle> _captureOutlines = new();

    private void OnBuilderBridgeChanged() => DispatcherQueue.TryEnqueue(CheckBuilderBridge);

    private void CheckBuilderBridge()
    {
        if (!IsLoaded) return;
        if (TutorialBuilderBridge.CapturePending && !_captureActive)
            BeginTargetCapture();
        if (TutorialBuilderBridge.TakePreview() is { } preview)
            _ = RunPreviewAsync(preview.TutorialId, preview.StepIndex);
    }

    private async System.Threading.Tasks.Task RunPreviewAsync(string tutorialId, int stepIndex)
    {
        try
        {
            _prefetchedLines.Clear();
            await _tutorials.StartAsync(tutorialId, stepIndex);
        }
        catch (Exception ex)
        {
            AppLog.Error("Tutorial preview failed", ex);
        }
    }

    private void BeginTargetCapture()
    {
        _captureActive = true;
        RefreshCaptureTargets();
        CaptureCanvas.Visibility = Visibility.Visible;
    }

    private void RefreshCaptureTargets()
    {
        foreach (var r in _captureOutlines) CaptureCanvas.Children.Remove(r);
        _captureOutlines.Clear();
        _captureBounds.Clear();
        _captureIds.Clear();

        foreach (var kv in TutorialTargetRegistry.Current.Snapshot())
        {
            try
            {
                var el = kv.Value;
                if (el.XamlRoot != XamlRoot || !el.IsLoaded) continue;
                if (el.ActualWidth <= 0 || el.ActualHeight <= 0) continue;
                var bounds = el.TransformToVisual(Root)
                    .TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                if (bounds.Width <= 0 || bounds.Height <= 0) continue;
                if (bounds.Right < 0 || bounds.Bottom < 0
                    || bounds.Left > Root.ActualWidth || bounds.Top > Root.ActualHeight) continue;

                var outline = new Rectangle
                {
                    Width = bounds.Width + 8,
                    Height = bounds.Height + 8,
                    Stroke = new SolidColorBrush(Color.FromArgb(200, 255, 200, 61)),
                    StrokeThickness = 1.5,
                    RadiusX = 6,
                    RadiusY = 6,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(outline, bounds.X - 4);
                Canvas.SetTop(outline, bounds.Y - 4);
                CaptureCanvas.Children.Insert(0, outline);
                _captureOutlines.Add(outline);
                _captureBounds.Add(bounds);
                _captureIds.Add(kv.Key);
            }
            catch
            {
                // Element mid-teardown — skip it.
            }
        }
    }

    private void CaptureCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_captureActive) return;
        var p = e.GetCurrentPoint(CaptureCanvas).Position;

        // Smallest containing target wins, so nested controls stay pickable.
        int best = -1;
        double bestArea = double.MaxValue;
        for (int i = 0; i < _captureBounds.Count; i++)
        {
            var b = _captureBounds[i];
            if (p.X < b.Left || p.X > b.Right || p.Y < b.Top || p.Y > b.Bottom) continue;
            double area = b.Width * b.Height;
            if (area < bestArea)
            {
                bestArea = area;
                best = i;
            }
        }

        _captureHoverIndex = best;
        if (best < 0)
        {
            CaptureHover.Visibility = Visibility.Collapsed;
            CaptureLabel.Visibility = Visibility.Collapsed;
            return;
        }

        var r = _captureBounds[best];
        CaptureHover.Width = r.Width + 8;
        CaptureHover.Height = r.Height + 8;
        Canvas.SetLeft(CaptureHover, r.X - 4);
        Canvas.SetTop(CaptureHover, r.Y - 4);
        CaptureHover.Visibility = Visibility.Visible;

        CaptureLabelText.Text = _captureIds[best];
        CaptureLabel.Visibility = Visibility.Visible;
        Canvas.SetLeft(CaptureLabel, Math.Max(4, Math.Min(r.X, Root.ActualWidth - 240)));
        Canvas.SetTop(CaptureLabel, Math.Min(r.Bottom + 6, Root.ActualHeight - 34));
    }

    private void CaptureCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_captureActive) return;
        e.Handled = true;
        var props = e.GetCurrentPoint(CaptureCanvas).Properties;
        if (props.IsRightButtonPressed)
        {
            EndTargetCapture(null);
            return;
        }
        if (_captureHoverIndex >= 0 && _captureHoverIndex < _captureIds.Count)
            EndTargetCapture(_captureIds[_captureHoverIndex]);
    }

    private void EndTargetCapture(string? picked)
    {
        _captureActive = false;
        foreach (var r in _captureOutlines) CaptureCanvas.Children.Remove(r);
        _captureOutlines.Clear();
        _captureBounds.Clear();
        _captureIds.Clear();
        _captureHoverIndex = -1;
        CaptureHover.Visibility = Visibility.Collapsed;
        CaptureLabel.Visibility = Visibility.Collapsed;
        CaptureCanvas.Visibility = Visibility.Collapsed;
        TutorialBuilderBridge.CompleteCapture(picked);
    }

    // ================================================================
    // Tutorial Builder step preview: the coach card, highlight and
    // arrow render for the step being edited (no tutorial running).
    // Dragging the card saves its position as a fraction of the host;
    // dragging the arrow grip saves the tip as a fraction of the
    // TARGET's bounds — locked to the control, so both scale with the
    // window instead of storing brittle pixel coordinates.
    // ================================================================

    private bool DesignPreviewActive => TutorialBuilderBridge.PreviewStep is not null && !_tutorials.IsActive;

    private double? _pendingCardFx;
    private double? _pendingCardFy;
    private Point? _previewAnchorOverride;
    private (double X0, double Y0, double X1, double Y1)? _previewHighlightOverride;
    private HashSet<int> _knownGuidePopups = new();

    /// <summary>
    /// Keeps the guide popup open and ABOVE every other popup: WinUI stacks popups by open
    /// order, so whenever a popup we have not seen before appears (a menu, a drop-down), the
    /// guide popup is re-opened to jump back to the top of the popup layer.
    /// </summary>
    private void EnsureGuideOnTop()
    {
        bool anyVisible = TargetHighlight.Visibility == Visibility.Visible
            || LeaderPath.Visibility == Visibility.Visible;
        if (!anyVisible)
        {
            if (GuidePopup.IsOpen) GuidePopup.IsOpen = false;
            _knownGuidePopups.Clear();
            return;
        }

        bool newPopupAppeared = false;
        var current = new HashSet<int>();
        try
        {
            foreach (var pop in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
            {
                if (ReferenceEquals(pop, GuidePopup)) continue;
                int key = pop.GetHashCode();
                current.Add(key);
                if (!_knownGuidePopups.Contains(key)) newPopupAppeared = true;
            }
        }
        catch
        {
            // XamlRoot mid-teardown — leave the popup as-is.
        }
        _knownGuidePopups = current;

        if (!GuidePopup.IsOpen)
        {
            GuidePopup.IsOpen = true;
        }
        else if (newPopupAppeared)
        {
            GuidePopup.IsOpen = false;
            GuidePopup.IsOpen = true;
        }
    }
    private Rect _lastRawTargetBounds;
    private Rect _lastHighlightRect;
    private bool _gripDragging;
    private bool _hlDragging;
    private bool _hlDraggingTopLeft;

    private void OnPreviewStepChanged() => DispatcherQueue.TryEnqueue(SyncPreview);

    private void SyncPreview()
    {
        if (!IsLoaded || _tutorials.IsActive) return;   // a live tutorial always wins

        var step = TutorialBuilderBridge.PreviewStep;
        if (step is null)
        {
            _pollTimer.Stop();
            CoachCard.Visibility = Visibility.Collapsed;
            HideGuide();
            return;
        }

        _previewAnchorOverride = null;
        _previewHighlightOverride = null;
        CoachBarTitle.Text = "Step preview";
        CoachBarProgress.Text = "builder";
        StepTitle.Text = step.Title;
        StepBody.Text = step.Body;
        NextButton.Visibility = step.ShowNextButton ? Visibility.Visible : Visibility.Collapsed;
        SkipButton.Visibility = Visibility.Collapsed;
        DeferredActionBar.Visibility = Visibility.Collapsed;
        ApplyIllustrations(step);
        StruggleTipText.Text = string.Empty;
        CoachCard.Visibility = Visibility.Visible;

        if (step.CardPosX is { } fx && step.CardPosY is { } fy)
        {
            _pendingCardFx = fx;
            _pendingCardFy = fy;
        }
        else
        {
            _pendingCardFx = null;
            _pendingCardFy = null;
            ApplyCardPlacement(step);
        }

        _pollTimer.Start();
        UpdateGuideGraphics();
    }

    /// <summary>Moves the card so its center sits at (fx, fy) of the host. False until the card
    /// has been measured (retried from the poll tick).</summary>
    private bool TryApplyCardFraction(double fx, double fy)
    {
        if (CoachCard.ActualWidth < 1 || ActualWidth < 40) return false;
        Rect b;
        try
        {
            b = CoachCard.TransformToVisual(Root)
                .TransformBounds(new Rect(0, 0, CoachCard.ActualWidth, CoachCard.ActualHeight));
        }
        catch
        {
            return false;
        }
        CardOffset.X += fx * ActualWidth - (b.X + b.Width / 2);
        CardOffset.Y += fy * ActualHeight - (b.Y + b.Height / 2);
        ClampCardOnScreen();
        return true;
    }

    private void ReportCardFraction()
    {
        try
        {
            var b = CoachCard.TransformToVisual(Root)
                .TransformBounds(new Rect(0, 0, CoachCard.ActualWidth, CoachCard.ActualHeight));
            if (ActualWidth < 40 || ActualHeight < 40) return;
            TutorialBuilderBridge.NotifyCardPosition(
                (b.X + b.Width / 2) / ActualWidth,
                (b.Y + b.Height / 2) / ActualHeight);
        }
        catch
        {
            // Card mid-teardown — nothing to report.
        }
    }

    private void ArrowGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!DesignPreviewActive) return;
        _gripDragging = true;
        ArrowGrip.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void ArrowGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_gripDragging) return;
        var r = _lastRawTargetBounds;
        if (r.Width < 1 || r.Height < 1) return;
        var p = e.GetCurrentPoint(Root).Position;
        // Locked to the item: the anchor is clamped inside the target's own bounds.
        _previewAnchorOverride = new Point(
            Math.Clamp((p.X - r.X) / r.Width, 0, 1),
            Math.Clamp((p.Y - r.Y) / r.Height, 0, 1));
        UpdateGuideGraphics();
        e.Handled = true;
    }

    private void ArrowGrip_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_gripDragging) return;
        _gripDragging = false;
        ArrowGrip.ReleasePointerCapture(e.Pointer);
        if (_previewAnchorOverride is { } a)
            TutorialBuilderBridge.NotifyArrowAnchor(a.X, a.Y);
        e.Handled = true;
    }

    private void HighlightGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!DesignPreviewActive || sender is not FrameworkElement grip) return;
        var r = _lastRawTargetBounds;
        if (r.Width < 1 || r.Height < 1) return;

        _hlDragging = true;
        _hlDraggingTopLeft = ReferenceEquals(grip, HighlightGripTL);

        // Start from the box exactly as it is on screen, so grabbing one corner leaves the
        // other where the user sees it.
        _previewHighlightOverride ??= (
            (_lastHighlightRect.X - r.X) / r.Width,
            (_lastHighlightRect.Y - r.Y) / r.Height,
            (_lastHighlightRect.Right - r.X) / r.Width,
            (_lastHighlightRect.Bottom - r.Y) / r.Height);

        grip.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void HighlightGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_hlDragging || _previewHighlightOverride is not { } box) return;
        var r = _lastRawTargetBounds;
        if (r.Width < 1 || r.Height < 1) return;

        var p = e.GetCurrentPoint(Root).Position;
        // Locked to the item, with headroom: the box may extend up to one target-size past the
        // control on any side (fractions -1..2), so it can cover a whole row but not drift off.
        double fx = Math.Clamp((p.X - r.X) / r.Width, -1, 2);
        double fy = Math.Clamp((p.Y - r.Y) / r.Height, -1, 2);
        double minW = 8 / r.Width;
        double minH = 8 / r.Height;

        _previewHighlightOverride = _hlDraggingTopLeft
            ? (Math.Min(fx, box.X1 - minW), Math.Min(fy, box.Y1 - minH), box.X1, box.Y1)
            : (box.X0, box.Y0, Math.Max(fx, box.X0 + minW), Math.Max(fy, box.Y0 + minH));

        UpdateGuideGraphics();
        e.Handled = true;
    }

    private void HighlightGrip_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_hlDragging) return;
        _hlDragging = false;
        (sender as FrameworkElement)?.ReleasePointerCapture(e.Pointer);
        if (_previewHighlightOverride is { } b)
            TutorialBuilderBridge.NotifyHighlightBox(b.X0, b.Y0, b.X1, b.Y1);
        e.Handled = true;
    }
}
