#nullable enable
using System;

namespace FilmSenseStudio.Services;

/// <summary>
/// Registration points for app-wide keyboard shortcuts (MainWindow owns the accelerators; the
/// view-models owning the relevant state register their handlers here when constructed).
/// Ctrl+G generate · Ctrl+F fit · Ctrl+P Psi-only ⇄ both · Ctrl+D Delta-only ⇄ both ·
/// Ctrl+Y double-Y toggle · Ctrl+W nm ⇄ eV · Ctrl+O n,k ⇄ e1,e2 · Ctrl+Z undo · Ctrl+Shift+Z redo.
/// </summary>
public static class AppShortcuts
{
    /// <summary>Runs the main Fit (registered by the analysis panel's view-model; no-ops while busy).</summary>
    public static Action? FitRequested;

    /// <summary>Opens the Model report dialog and starts the assessment immediately
    /// (registered by the results panel; invoked by the AI-fit flow after its fit).</summary>
    public static Action? ModelReportRequested;

    /// <summary>Ctrl+P: show Psi alone; pressed again flips to Delta (registered by the graphs view-model).</summary>
    public static Action? TogglePsiOnly;

    /// <summary>Ctrl+D: show Delta alone; pressed again flips to Psi.</summary>
    public static Action? ToggleDeltaOnly;

    /// <summary>Brings the spectral (Psi/Delta) graph tab to the front, whatever plot tab is
    /// showing (registered by the graphs panel — Ctrl+P/Ctrl+D invoke it first).</summary>
    public static Action? ShowSpectralTab;

    /// <summary>Ctrl+Y: single ⇄ double Y axis on the spectral graph.</summary>
    public static Action? ToggleDoubleY;

    /// <summary>Loads a model into Analysis as File ▸ Open model does (registered by the layer stack; used by Map mode).</summary>
    public static Action<Model.ModelObject>? OpenModelRequested;
}
