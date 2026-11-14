using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Top-level view model for the dashboard. Aggregates the per-panel view models so the
/// dashboard's panels can each bind to their own slice of state.
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    public MeasurementViewModel Measurement { get; } = AppServices.MeasurementViewModel;

    public ResultsViewModel Results { get; } = new();

    /// <summary>The preview tile's Hardware Status.</summary>
    public HardwareStatusViewModel Hardware { get; } = new(AppServices.MeasurementViewModel, AppServices.FsApi);
}
