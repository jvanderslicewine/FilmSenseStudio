namespace FilmSenseStudio.Tutorial;

public enum TutorialCompletionKind
{
    ManualNext,
    /// <summary>User opened the Analysis File menu (flyout).</summary>
    FileFlyoutOpened,
    SampleFileOpened,
    AddLayerFlyoutOpened,
    /// <summary>Material library dialog opened (from File).</summary>
    MaterialLibraryOpened,
    SubstrateAdded,
    FilmCauchyAdded,
    ThicknessFitEnabled,
    CauchyAFitEnabled,
    CauchyBFitEnabled,
    ThicknessNearTarget,
    CauchyANearTarget,
    FitSucceeded,
    CFitEnabled,
    FitWithC,
    CFitDisabled,
    RoughnessToggleOn,
    FitWithRoughness,
    RoughnessDisabled,
    ResetInvoked,
    /// <summary>User right-clicked Reset and opened the model-history list.</summary>
    ResetHistoryOpened,
    NkTabSelected,
    SpectralTabSelected,
    /// <summary>User chose Save layer… from the layer context menu (dialog need not complete).</summary>
    SaveLayerInvoked,
    ProjectSaved,
    ModelCleared,
    ProjectOpened,
}

public enum TutorialPrepareAction
{
    None,
    OpenFileFlyout,
    OpenAddAboveFlyout,
    SelectNkTab,
    SelectSpectralTab,
    SelectSpectralPsi,
    SelectCauchyFilm,
    BringTargetIntoView,
    ShowResetHistoryFlyout,
    /// <summary>Demo: context menu → Save layer dialog, type SiNx, cancel (no file written).</summary>
    DemoSaveLayer,
}

/// <summary>Peak-matching overlays drawn on the spectral plot during scroll coaching.</summary>
public enum TutorialPeakGuideKind
{
    None,
    /// <summary>Vertical lines at measured vs model Ψ peak wavelength.</summary>
    WavelengthPeak,
    /// <summary>Horizontal lines at measured vs model Ψ peak amplitude.</summary>
    AmplitudePeak,
}

public enum TutorialIllustration
{
    None,
    MouseScroll,
    /// <summary>Mouse with the RIGHT button highlighted — for context-menu steps.</summary>
    MouseRightClick,
    /// <summary>Three Cauchy n(λ) curves: A alone, +B, +C (highlight via <see cref="TutorialCauchyHighlight"/>).</summary>
    DispersionCurve,
    /// <summary>Mock parameter row: name, value box, Fit/F checkbox.</summary>
    FitFlagCheckbox,
    /// <summary>Cauchy dispersion equation n(λ) = A + B/λ² + C/λ⁴.</summary>
    CauchyEquation,
    /// <summary>Cross-section sketch: transparent film on silicon substrate.</summary>
    FilmOnSilicon,
}

/// <summary>Which Cauchy term to emphasize in the equation illustration.</summary>
public enum TutorialCauchyHighlight
{
    None,
    A,
    B,
    C,
}

public enum TutorialCardPlacement
{
    Center,
    /// <summary>Left of center — clears the Analysis panel while editing parameters.</summary>
    LeftClearAnalysis,
    /// <summary>Park over Analysis so Graphs stay readable (peak guides, n/k, spectral).</summary>
    ClearOfGraphs,
    /// <summary>Shown until the user starts scrolling/nudging; then hidden with a compact chip.</summary>
    HideWhileWorking,
}

public sealed class TutorialStep
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }

    public string? TargetId { get; init; }

    /// <summary>
    /// Spoken narration for this step, written for the ear (no symbols or UI shorthand). Used both
    /// by the pre-generated audio pipeline (tools/generate_tutorial_audio.py names clips
    /// Assets/TutorialAudio/&lt;tutorialId&gt;/&lt;stepId&gt;.mp3) and as the text for the live
    /// speech-synthesizer fallback. Null = narrate the sanitized on-screen title + body.
    /// </summary>
    public string? Narration { get; init; }

    /// <summary>
    /// Condensed narration spoken instead of <see cref="Narration"/> when the user is moving
    /// fast (recent steps completed quickly, or the full narration keeps getting cut off).
    /// One short sentence; clip name &lt;stepId&gt;.short.mp3. Null = no fast variant.
    /// </summary>
    public string? NarrationShort { get; init; }

    /// <summary>
    /// A background/teaching step: the narrator must deliver the underlying concept before the
    /// action and is never compressed by pace heuristics (only an explicit user interruption
    /// shortens it). The narration leads the step's timing.
    /// </summary>
    public bool Conceptual { get; init; }

    /// <summary>
    /// The authored teaching script for this step — THE content source for live narration. The
    /// composer may rephrase, compress and react to the user, but may not teach anything that is
    /// not in this script (edit these strings to control exactly what the course covers).
    /// Null = fall back to <see cref="Narration"/> / <see cref="Body"/>.
    /// </summary>
    public string? TeachingScript { get; init; }

    public TutorialCompletionKind Completion { get; init; } = TutorialCompletionKind.ManualNext;
    public TutorialPrepareAction Prepare { get; init; } = TutorialPrepareAction.None;
    public TutorialIllustration Illustration { get; init; } = TutorialIllustration.None;
    public TutorialCauchyHighlight CauchyHighlight { get; init; } = TutorialCauchyHighlight.None;
    public TutorialCardPlacement Placement { get; init; } = TutorialCardPlacement.Center;

    /// <summary>Label shown in the Fit-flag row mockup (e.g. "A", "Thickness").</summary>
    public string? FitRowLabel { get; init; }

    /// <summary>Checkbox caption in the Fit-flag row mockup ("F" or "Fit").</summary>
    public string FitRowCheckLabel { get; init; } = "F";

    public bool ShowNextButton { get; init; }
    public bool AllowSkip { get; init; } = true;
    public string? StruggleTip { get; init; }

    /// <summary>When true, <see cref="TutorialService.ResolveBody"/> injects Fit Diff before/after stats.</summary>
    public bool ShowFitDiffComparison { get; init; }

    /// <summary>
    /// For <see cref="TutorialCompletionKind.ManualNext"/> steps: auto-advance after this many seconds
    /// (no Next button required). Null means the step waits for <see cref="ShowNextButton"/> / Exit.
    /// </summary>
    public double? AutoAdvanceSeconds { get; init; }

    /// <summary>
    /// Optional action line shown at the bottom of the coach card after
    /// <see cref="HighlightDelaySeconds"/> (e.g. “Click +”). The highlight/arrow to
    /// <see cref="TargetId"/> is also deferred until then.
    /// </summary>
    public string? DeferredActionText { get; init; }

    /// <summary>Seconds to wait before showing <see cref="DeferredActionText"/> and the target arrow.</summary>
    public double? HighlightDelaySeconds { get; init; }

    /// <summary>
    /// Authored card position (Tutorial Builder preview drag): the card CENTER as a fraction of
    /// the coach-host size (0..1 each), so it scales with the window. Null = automatic placement.
    /// </summary>
    public double? CardPosX { get; init; }
    public double? CardPosY { get; init; }

    /// <summary>
    /// Authored arrow tip as a fraction WITHIN the target element's own bounds (0..1 each) — the
    /// tip stays locked to the control across window sizes and layout shifts. Null = automatic.
    /// </summary>
    public double? ArrowAnchorX { get; init; }
    public double? ArrowAnchorY { get; init; }

    /// <summary>
    /// Authored highlight box: corners as fractions of the target element's bounds (top-left
    /// X0,Y0 to bottom-right X1,Y1; values may run past 0..1 to cover neighbors, e.g. a whole
    /// row). Locked to the control, so the box scales and moves with it. All four null = the
    /// automatic box (element bounds + padding).
    /// </summary>
    public double? HighlightX0 { get; init; }
    public double? HighlightY0 { get; init; }
    public double? HighlightX1 { get; init; }
    public double? HighlightY1 { get; init; }
}
