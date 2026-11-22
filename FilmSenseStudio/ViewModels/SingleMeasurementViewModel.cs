using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Backs the "Single" page of the Measurement panel: take a single measurement, optionally push
/// it straight into the analysis pipeline, and show the returned parameters.
/// </summary>
public sealed partial class SingleMeasurementViewModel : ObservableObject
{
    private readonly MeasurementViewModel _shared;
    private readonly MeasurementCoordinator _coordinator;

    [ObservableProperty]
    private string _resultText = "No measurement yet.";


    public SingleMeasurementViewModel(MeasurementViewModel shared, MeasurementCoordinator coordinator)
    {
        _shared = shared;
        _coordinator = coordinator;
    }

    public void NotifyCanExecuteChanged() => MeasureCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanMeasure))]
    private Task MeasureAsync()
    {
        if (_shared.IsTransmissionMeasurement)
        {
            // FS-API has no transmission-intensity acquisition yet; never fall back to ellipsometry silently.
            _shared.StatusNote = "Transmission intensity measurements aren't available from the instrument yet.";
            return Task.CompletedTask;
        }
        return MeasureWithAsync(_shared.AcquisitionTimeSeconds, _shared.HighAccuracy, _shared.MeasurementLogDetail);
    }

    /// <summary>
    /// One measurement: align (with a mapping stage, its Z auto-align; otherwise the pop-up), measure with this time
    /// and high accuracy, load it into Analysis and keep it in the history. Map mode's Single Point recipe measures here too.
    /// </summary>
    /// <param name="detail">The history entry's description, given whether the measurement was high accuracy.</param>
    /// <param name="aligned">The caller has aligned already (it clears the screen only once the measurement goes ahead).</param>
    internal async Task MeasureWithAsync(double seconds, bool highAccuracy, Func<bool, string> detail, bool aligned = false)
    {
        // Simulation: the measurement is generated from the Analysis model at 65° (so it fits); no model = no measurement.
        string? simText = null;
        if (AppServices.Instrument.UseSimulation)
        {
            try
            {
                simText = AppServices.Analysis.BuildSimulatedSingleMeasurement(65.0, noise: 0.0);   // exact model values
            }
            catch (InvalidOperationException ex)
            {
                _shared.StatusNote = ex.Message;
                return;
            }
        }

        // Align first: the stage's Z auto-align, or the pop-up, which enables Measure only once the sample is aligned.
        if (!aligned && !await _shared.EnsureAlignedAsync("Measure")) return;

        if (simText is not null)
            AppServices.Instrument.ConfigureSimulatedSingle(simText);

        MeasurementLogEntry? logged = null;
        HighAccuracyScope? zone = null;
        _shared.IsBusy = true;
        try
        {
            // Live alignment shares the dynamic engine; stop it before measuring.
            await _shared.StopAlignmentIfActiveAsync();

            // With a scan pattern selected, the instrument would run its own map instead of one measurement.
            if (_shared.HasStage) await _shared.Api.SetScanPatternAsync(0);

            // High accuracy = the FS-1's Zone Average, for this measurement; its own setting comes back after.
            zone = await HighAccuracyScope.BeginAsync(_shared.Api, highAccuracy, dynamic: false);

            // Always loads the newly measured data into the Analysis window.
            var result = await _coordinator.AcquireSingleAsync(_shared.SelectedModel?.Index, seconds);

            ResultText = FormatParameters(result.Parameters);
            _shared.UpdateAlignmentFromParameters(result.Parameters);
            if (result.DataBytes is not { Length: > 0 }) _shared.StatusNote = "The measurement failed: the instrument returned no data.";

            // Every measurement is kept in the measurement history (no "save data" step to forget).
            logged = _shared.LogMeasurement(result.DataBytes, "Single Point", detail(zone.Single));
        }
        catch (Exception ex)
        {
            ResultText = $"Measurement failed: {ex.Message}";
            _shared.StatusNote = ResultText;
        }
        finally
        {
            if (zone is not null) await zone.EndAsync();
            _shared.IsBusy = false;
        }

        // "Name file at measurement time": ask for its name now that the data is captured.
        await _shared.PromptNameAsync(logged);
    }

    private bool CanMeasure() => _shared.IsConnected && !_shared.IsBusy && !_shared.CalibrationRequiredNow;

    private static string FormatParameters(IReadOnlyList<FsParameter> parms)
    {
        if (parms.Count == 0) return "No parameters returned.";
        var sb = new StringBuilder();
        foreach (var p in parms)
            sb.AppendLine($"{p.Name} = {p.Value:0.####}");
        return sb.ToString().TrimEnd();
    }
}
