using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Backs the "Dynamic" page of the Measurement panel: start/stop/pause/trigger a live acquisition and
/// the running point count. On Stop the captured series loads into Analysis automatically; all viewing
/// (measurement parameters and model parameters vs time) happens on the Graphs · Dynamic tab.
/// </summary>
public sealed partial class DynamicMeasurementViewModel : ObservableObject
{
    private readonly MeasurementViewModel _shared;
    private readonly IFsApiService _api;
    private readonly MeasurementCoordinator _coordinator;
    private readonly DispatcherQueue _dispatcher;

    /// <summary>FS-8 LED wavelengths (nm) used for a model-driven dynamic simulation when no measured grid
    /// is already available to generate the simulated spectra at.</summary>
    private static readonly double[] DefaultSimWavelengths =
        { 368.64, 450.78, 519.63, 593.75, 656.19, 732.33, 851.09, 944.59 };

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private int _pointCount;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public DynamicSeries Series => _coordinator.Dynamic;

    // ---- Fast Mode (FS-API cmd 67): ultra-fast dynamic acquisition without the full analyzer sweep ----
    /// <summary>When on, Start sends Set Fast Mode (cmd 67) before Start Dynamic, so the polarizer/analyzer
    /// is not driven through a full measurement (scans only the selected wavelengths, much faster).</summary>
    [ObservableProperty]
    private bool _fastModeEnabled;

    /// <summary>Fast-Mode acquisition time: 0=2.5ms, 1=1.3, 2=0.8, 3=0.5, 4=0.4. Default 0.8 ms.</summary>
    [ObservableProperty]
    private int _fastAcqTimeIndex = 2;

    /// <summary>Fast-Mode gain: 0=1×, 1=3×, 2=6×, 3=12×. Default 1×.</summary>
    [ObservableProperty]
    private int _fastGainIndex;

    /// <summary>Skip dark correction (faster but noisier). Default off, i.e. dark correction stays on.</summary>
    [ObservableProperty]
    private bool _fastNoDarkCorrection;

    /// <summary>Selectable wavelengths (LED indices) to scan in Fast Mode; default all selected.</summary>
    public ObservableCollection<FastWavelengthItem> FastWavelengths { get; } = new();

    /// <summary>(Re)builds the Fast-Mode wavelength list from the active scan grid / last measurement
    /// (falls back to 8 LED indices), preserving the current selection. Called when the settings open.</summary>
    public void RefreshFastWavelengths()
    {
        double[] wls = _coordinator.Wavelengths;
        if (wls.Length == 0)
            wls = AppServices.Analysis?.MeasuredData?.Wavelengths ?? Array.Empty<double>();

        bool hadAny = FastWavelengths.Count > 0;
        var prevSel = new HashSet<int>(FastWavelengths.Where(w => w.Selected).Select(w => w.Index));

        FastWavelengths.Clear();
        int n = wls.Length > 0 ? wls.Length : 8;
        for (int i = 0; i < n; i++)
        {
            double nm = i < wls.Length ? wls[i] : 0.0;
            // Default to a SINGLE wavelength (the 2nd, index 1) for the fastest rate; once the user has
            // made a selection, preserve it across refreshes.
            bool sel = hadAny ? prevSel.Contains(i) : i == 1;
            FastWavelengths.Add(new FastWavelengthItem(i, nm, sel));
        }
    }

    /// <summary>Makes the Fast-Mode picker show real nm: if the LED wavelengths aren't known yet but the
    /// instrument is connected, capture the grid (reuses already-loaded data; only takes one measurement
    /// if nothing is loaded) so the list reads "365 nm" etc. instead of "LED 0". Then refreshes.</summary>
    public async Task EnsureFastWavelengthsAsync()
    {
        bool known = _coordinator.Wavelengths.Length > 0
            || (AppServices.Analysis?.MeasuredData?.Wavelengths?.Length ?? 0) > 0;
        if (!known && _shared.IsConnected && !_shared.IsBusy && !IsRunning)
        {
            try { await _coordinator.CaptureDynamicGridAsync(); }
            catch { /* leave the LED-index fallback */ }
        }
        RefreshFastWavelengths();
    }


    public DynamicMeasurementViewModel(MeasurementViewModel shared, IFsApiService api, MeasurementCoordinator coordinator)
    {
        _shared = shared;
        _api = api;
        _coordinator = coordinator;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _coordinator.Dynamic.Updated += OnSeriesUpdated;
        RefreshFastWavelengths();
    }

    public void NotifyCanExecuteChanged()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        PauseResumeCommand.NotifyCanExecuteChanged();
        TriggerCommand.NotifyCanExecuteChanged();
    }

    private void OnSeriesUpdated(object? sender, EventArgs e)
        => _dispatcher.TryEnqueue(() => PointCount = Series.Count);

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (_shared.IsTransmissionMeasurement)
        {
            // FS-API has no transmission-intensity acquisition yet; never fall back to ellipsometry silently.
            _shared.StatusNote = "Transmission intensity measurements aren't available from the instrument yet.";
            return;
        }

        // Align first: the pop-up enables Start only once the sample is aligned.
        if (!await _shared.EnsureAlignedAsync("Start")) return;

        _shared.IsBusy = true;
        try
        {
            StatusMessage = string.Empty;

            // Live alignment shares the dynamic engine; stop it before a real measurement.
            await _shared.StopAlignmentIfActiveAsync();

            // High accuracy = the FS-1's Zone Average, for this run; its own setting comes back at Stop.
            _zone = await HighAccuracyScope.BeginAsync(_api, _shared.HighAccuracy, dynamic: true);

            if (_shared.AcquisitionTimeSeconds > 0)
                await _api.SetAcquisitionTimeAsync((float)_shared.AcquisitionTimeSeconds);
            if (_shared.SelectedModel is { Index: >= 0 } model)
                await _api.SetModelAsync(model.Index);

            _coordinator.BeginDynamic();

            // In simulation mode, generate the dynamic stream from the analysis MODEL: sweep its
            // Min/Max/Increment parameters over time so the raw Psi/Delta/N/C/S plot LIVE (and the live
            // per-point fit recovers the model parameters live), exactly like a real acquisition.
            if (AppServices.Instrument.UseSimulation)
            {
                double[] wls =
                    AppServices.Analysis?.MeasuredData?.Wavelengths is { Length: > 0 } mw ? mw
                    : _coordinator.Wavelengths.Length > 0 ? _coordinator.Wavelengths
                    : DefaultSimWavelengths;
                IReadOnlyList<IReadOnlyList<FsParameter>> frames;
                try
                {
                    frames = await Task.Run(() => AppServices.Analysis.BuildDynamicSimulationFrames(wls, 65.0));
                }
                catch (Exception ex)
                {
                    // No model / no swept parameter: prompt the user instead of streaming a built-in film.
                    StatusMessage = ex.Message;
                    _coordinator.EndDynamicCapture();
                    return;
                }

                _coordinator.SetDynamicGrid(wls);                        // live rebuild maps W{i} -> these nm
                AppServices.Instrument.ConfigureSimulatedDynamic(frames); // the simulator replays them
            }
            else
            {
                // Capture the wavelength grid / lineshapes once so the live stream (no nm values) can be
                // rebuilt into a dataset in memory; reuses already-loaded data or takes one measurement.
                await _coordinator.CaptureDynamicGridAsync();
            }

            // Fast Mode (cmd 67): set it up just before Start Dynamic (it auto-clears when dynamic stops,
            // so it must be re-sent each run). The FS-API recommends a few-second settle before starting
            // to minimize drift. Scans only the selected wavelengths, with no full analyzer/polarizer sweep.
            if (FastModeEnabled)
            {
                var idx = FastWavelengths.Where(w => w.Selected).Select(w => w.Index).ToArray();
                if (idx.Length == 0) idx = new[] { 0 }; // must scan at least one wavelength
                await _api.SetFastModeAsync(FastNoDarkCorrection, FastAcqTimeIndex, FastGainIndex, idx);
                await Task.Delay(2500);
            }

            PointCount = 0;

            // Open the streaming (4001) socket BEFORE Start Dynamic so the listener is connected and
            // waiting when the instrument begins pushing points. The FS-1 pushes nothing until Start
            // Dynamic, so opening early is safe. This matters for Fast Mode, which acquires at 0.4-2.5
            // ms/point: with the old order (socket opened AFTER Start Dynamic) the first burst - or the
            // whole short run - was pushed before the socket connected and was lost ("no data at all").
            // (Live alignment never opens this socket; it polls Get Parms on the command socket.)
            _api.StartDataStream();
            await Task.Delay(300); // let the 4001 socket finish connecting before the stream starts

            if (await _api.StartDynamicAsync())
            {
                IsRunning = true;
                IsPaused = false;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Start failed: {ex.Message}";
        }
        finally
        {
            if (!IsRunning) await EndZoneAsync();   // it never started
            _shared.IsBusy = false;
            NotifyCanExecuteChanged();
        }
    }

    /// <summary>The run's high accuracy (Zone Average) setting, until Stop puts the instrument's own back.</summary>
    private HighAccuracyScope? _zone;

    /// <summary>The series was zone averaged.</summary>
    private bool _zoneAveraged;

    private async Task EndZoneAsync()
    {
        if (_zone is not { } zone) return;
        _zone = null;
        _zoneAveraged = zone.Dynamic;
        await zone.EndAsync();
    }

    /// <summary>If the live 4001 stream captured fewer points than the instrument actually stored (cmd 56),
    /// re-fetch the full authoritative per-point results (cmd 59) on the command socket and rebuild the
    /// series. This guarantees the captured data survives even when a fast burst out-ran the live socket.</summary>
    private async Task BackfillMissedPointsAsync()
    {
        // ONLY recover when the live stream captured NOTHING (e.g. the 4001 socket never connected). When
        // points DID stream, leave them completely alone: an earlier "clear + re-fetch every point via cmd
        // 59" version wiped a good multi-thousand-point series whenever cmd 59 erred on the FS-8, which then
        // dropped the load into the unparseable binary Save-External path ("Film_Sense_Dyn_Bin_Data").
        if (_coordinator.Dynamic.Count > 0) return;
        try
        {
            var status = await _api.GetDynamicStatusAsync();
            int instrumentCount = Math.Min(status?.PointCount ?? 0, 10000); // cap: cmd 59 is one round-trip/point
            for (int i = 0; i < instrumentCount; i++)
            {
                var pars = await _api.GetDynamicParameterResultsAsync(i);
                if (pars is { Count: > 0 })
                    _coordinator.Dynamic.Add(new FsDynamicPoint(i, pars));
            }
            PointCount = _coordinator.Dynamic.Count;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not back-fill points: {ex.Message}";
        }
    }

    private bool CanStart() => _shared.IsConnected && !_shared.IsBusy && !IsRunning && !_shared.CalibrationRequiredNow;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        try
        {
            _api.StopDataStream();
            await _api.StopDynamicAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Stop failed: {ex.Message}";
        }
        finally
        {
            _coordinator.EndDynamicCapture();
            IsRunning = false;
            IsPaused = false;
            NotifyCanExecuteChanged();
        }
        await EndZoneAsync();

        // Recover any points the live socket missed (e.g. a Fast-Mode burst that out-ran the 4001 connect)
        // from the instrument's authoritative stored results before building the series.
        await BackfillMissedPointsAsync();

        // The captured series always loads into Analysis on Stop (no manual step); view it on Graphs · Dynamic.
        await LoadDynamicSafeAsync();

        // Every captured series is kept in the measurement history (no "save data" step to forget).
        MeasurementLogEntry? logged = null;
        try
        {
            var bytes = AppServices.Analysis.BuildDynamicSaveBytes();
            if (bytes is { Length: > 0 })
                logged = _shared.LogMeasurement(bytes, "Real Time", $"{PointCount} points  ·  {_shared.MeasurementLogDetail(_zoneAveraged)}");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not log the series: {ex.Message}";
        }
        await _shared.PromptNameAsync(logged);   // "Name file at measurement time"
    }

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task PauseResumeAsync()
    {
        try
        {
            if (IsPaused)
            {
                await _api.ResumeDynamicAsync();
                IsPaused = false;
            }
            else
            {
                await _api.PauseDynamicAsync();
                IsPaused = true;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Pause/Resume failed: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task TriggerAsync()
    {
        try
        {
            await _api.TriggerDynamicAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Trigger failed: {ex.Message}";
        }
    }

    private async Task LoadDynamicSafeAsync()
    {
        try
        {
            bool ok = await _coordinator.LoadDynamicIntoAnalysisAsync();
            if (!ok)
            {
                // Points may have been captured yet still not assembled (e.g. an empty parameter stream);
                // never claim "no data" when points exist. (A model-driven run that streams only fit
                // parameters now loads as a scalars-only series, so this branch is the genuine-nothing case.)
                int n = _coordinator.Dynamic.Count;
                StatusMessage = n > 0
                    ? $"Captured {n} points, but they carried no usable parameters to load — see the log."
                    : "No dynamic data was returned to load.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Load into Analysis failed: {ex.Message}";
        }
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseResumeText));
        NotifyCanExecuteChanged();
        _shared.NotifyShowProgress(); // keep the progress bar up for the whole dynamic run
    }

    partial void OnIsPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseResumeText));
        _shared.NotifyHardwareStatus();
    }

    public string PauseResumeText => IsPaused ? "Resume" : "Pause";
}

/// <summary>One selectable wavelength (LED index) in the Fast-Mode settings.</summary>
public sealed partial class FastWavelengthItem : ObservableObject
{
    public int Index { get; }
    public double Nm { get; }

    [ObservableProperty]
    private bool _selected;

    public FastWavelengthItem(int index, double nm, bool selected)
    {
        Index = index;
        Nm = nm;
        _selected = selected;
    }

    /// <summary>Shows the wavelength in nm when known, otherwise the LED index.</summary>
    public string Label => Nm > 0 ? $"{Nm:0} nm" : $"LED {Index}";
}
