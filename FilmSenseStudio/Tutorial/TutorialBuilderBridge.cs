using System;

namespace FilmSenseStudio.Tutorial;

/// <summary>
/// Connects the Tutorial Builder window to the main window's coach host: on-screen target
/// picking (capture mode) and run-from-step previews. Pending state is held here so a request
/// made while the Dashboard is not loaded is honored once it is (ShellPage navigates there on
/// <see cref="Changed"/>; the coach host consumes the pending work when loaded).
/// </summary>
public static class TutorialBuilderBridge
{
    /// <summary>Pending state changed — ShellPage navigates to the Dashboard, coach host consumes.</summary>
    public static event Action? Changed;

    /// <summary>Capture finished: the picked target id, or null when cancelled.</summary>
    public static event Action<string?>? TargetPicked;

    public static bool CapturePending { get; private set; }
    public static (string TutorialId, int StepIndex)? PreviewPending { get; private set; }

    public static void RequestCapture()
    {
        CapturePending = true;
        Changed?.Invoke();
    }

    /// <summary>Design-time step preview: the coach host renders this step's card/arrow/highlight
    /// live (no tutorial running) so the builder can position them by dragging.</summary>
    public static TutorialStep? PreviewStep { get; private set; }
    public static event Action? PreviewStepChanged;

    /// <summary>Card center dragged in preview — fractions of the coach-host size.</summary>
    public static event Action<double, double>? CardPositionEdited;

    /// <summary>Arrow tip dragged in preview — fractions within the target element's bounds.</summary>
    public static event Action<double, double>? ArrowAnchorEdited;

    /// <summary>Highlight box resized in preview — corner fractions of the target's bounds.</summary>
    public static event Action<double, double, double, double>? HighlightBoxEdited;

    public static void ShowStepPreview(TutorialStep step)
    {
        PreviewStep = step;
        PreviewStepChanged?.Invoke();
        Changed?.Invoke();   // ShellPage brings the Dashboard up so the preview has a stage
    }

    public static void ClearStepPreview()
    {
        if (PreviewStep is null) return;
        PreviewStep = null;
        PreviewStepChanged?.Invoke();
    }

    public static void NotifyCardPosition(double fx, double fy) => CardPositionEdited?.Invoke(fx, fy);
    public static void NotifyArrowAnchor(double fx, double fy) => ArrowAnchorEdited?.Invoke(fx, fy);

    public static void NotifyHighlightBox(double x0, double y0, double x1, double y1)
        => HighlightBoxEdited?.Invoke(x0, y0, x1, y1);

    public static void CompleteCapture(string? targetId)
    {
        CapturePending = false;
        TargetPicked?.Invoke(targetId);
    }

    public static void RequestPreview(string tutorialId, int stepIndex)
    {
        PreviewPending = (tutorialId, stepIndex);
        Changed?.Invoke();
    }

    public static (string TutorialId, int StepIndex)? TakePreview()
    {
        var p = PreviewPending;
        PreviewPending = null;
        return p;
    }
}
