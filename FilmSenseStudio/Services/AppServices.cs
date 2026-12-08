using System;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Tutorial;
using FilmSenseStudio.ViewModels;

namespace FilmSenseStudio.Services;

/// <summary>
/// Minimal service locator. Provides shared singletons of the (mocked) instrument service and
/// the analysis session (real, backed by the ported optical model + optimizer).
/// </summary>
public static class AppServices
{
    /// <summary>The routed instrument service (real client + simulator behind a toggle).</summary>
    public static InstrumentService Instrument { get; } = new InstrumentService();

    public static IFsApiService FsApi => Instrument;

    public static AnalysisSession Analysis { get; } = CreateAnalysis();

    private static AnalysisSession CreateAnalysis()
    {
        var session = new AnalysisSession();
        // The Additional Parameters belong to the model (they name its layers): a new model starts them over.
        session.NewModelLoaded += (_, _) => AdditionalParameters.Reset();
        return session;
    }

    private static MapViewModel? _map;

    /// <summary>Shared wafer-map view model (large Graphs map + compact Results preview stay in sync).</summary>
    public static MapViewModel Map => _map ??= new MapViewModel();

    /// <summary>Bridges instrument acquisitions into the analysis session and tracks dynamic series.</summary>
    public static MeasurementCoordinator Measurement { get; } = new MeasurementCoordinator(Instrument, Analysis);

    private static MeasurementViewModel? _measurementViewModel;

    /// <summary>
    /// Shared Measurement view model reused by the dashboard and the setup wizard. Created lazily
    /// on first access (must be the UI thread, since it captures the dispatcher). This keeps a
    /// single instrument connection and avoids duplicate auto-connect attempts.
    /// </summary>
    public static MeasurementViewModel MeasurementViewModel =>
        _measurementViewModel ??= new MeasurementViewModel();

    private static TutorialService? _tutorials;

    /// <summary>In-app coach / tutorial orchestrator (lazy; safe to touch from UI thread).</summary>
    public static TutorialService Tutorials => _tutorials ??= new TutorialService(Analysis);
}
