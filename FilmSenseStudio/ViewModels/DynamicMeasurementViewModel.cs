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

    /// <summary>A Fast Mode run's progress from the instrument (its point count, rate, when its store fills); empty otherwise.</summary>
    [ObservableProperty]
    private string _runProgressText = string.Empty;

    public DynamicSeries Series => _coordinator.Dynamic;

    // ---- Fast Mode (FS-API cmd 67): ultra-fast dynamic acquisition without the full analyzer sweep ----
    /// <summary>When on, Start sends Set Fast Mode (cmd 67) before Start Dynamic, so the polarizer/analyzer
    /// is not driven through a full measurement (scans only the selected wavelengths, much faster).</summary>
    [ObservableProperty]
    private bool _fastModeEnabled;

    /// <summary>High accuracy applies to the run: the firmware skips Zone Average in Fast Mode (DynMeas.cpp).</summary>
    public bool HighAccuracyApplies => !FastModeEnabled;

    partial void OnFastModeEnabledChanged(bool value) => OnPropertyChanged(nameof(HighAccuracyApplies));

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

    /// <summary>(Re)builds the Fast-Mode wavelength list from the connected instrument's grid (falls back to "LED n" for
    /// each LED), preserving the current selection. Called when the settings open.</summary>
    public void RefreshFastWavelengths()
    {
        // Only the instrument's own grid: loaded data may be a file from another instrument, or a Fast Mode run's few LEDs.
        double[] wls = _coordinator.InstrumentWavelengths;
        int leds = _api.Api2Info?.LedCount ?? 8;
        // cmd 67 takes hardware LED numbers, while a measured grid skips the first 1-3 LEDs when the instrument is set to
        // skip UV (FilmCalc.cpp CopyLEDwvls: DW[i] = LED[i + NoUV]). Without the LED count (pre-9 firmware), none skipped.
        int skip = _api.Api2Info is { } info && wls.Length > 0 ? info.LedCount - wls.Length : 0;
        if (skip is < 0 or > 3) { wls = Array.Empty<double>(); skip = 0; }   // not this instrument's grid

        var prevSel = new HashSet<int>(FastWavelengths.Where(w => w.Selected).Select(w => w.Index));

        FastWavelengths.Clear();
        int n = wls.Length > 0 ? wls.Length : leds;
        // Keep the user's selection while it names LEDs in this list (an LED the instrument skips is never lit, and a
        // run on it records nothing); otherwise default to a SINGLE wavelength (the 2nd) for the fastest rate.
        bool keep = Enumerable.Range(skip, n).Any(prevSel.Contains);
        for (int i = 0; i < n; i++)
        {
            int led = skip + i;
            double nm = i < wls.Length ? wls[i] : 0.0;
            bool sel = keep ? prevSel.Contains(led) : i == 1;
            FastWavelengths.Add(new FastWavelengthItem(led, nm, sel));
        }
    }

    /// <summary>Makes the Fast-Mode picker show real nm: if the instrument's LED wavelengths aren't known yet on this
    /// connection, capture the grid (one measurement) so the list reads "365 nm" etc. instead of "LED 0". Then refreshes.</summary>
    public async Task EnsureFastWavelengthsAsync()
    {
        bool known = _coordinator.InstrumentWavelengths.Length > 0;
        if (!known && _shared.IsConnected && !_shared.IsBusy && !_shared.IsAligning && !IsRunning)
        {
            _shared.IsBusy = true;   // a measurement: Start, Measure and live alignment wait for it
            try { await _coordinator.CaptureDynamicGridAsync(); }
            catch { /* leave the LED-index fallback */ }
            finally { _shared.IsBusy = false; }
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
        _api.InstrumentRestarted += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (IsRunning || _stopping) _endNote = RestartNote(StreamEndedAtStart);
        });
        _api.DataStreamEnded += (_, _) => _dispatcher.TryEnqueue(() => _ = ReopenEndedStreamAsync());
        _fastTimer = _dispatcher.CreateTimer();
        _fastTimer.Interval = TimeSpan.FromSeconds(1);
        _fastTimer.Tick += async (_, _) => await PollFastModeAsync();
        RefreshFastWavelengths();
    }

    // ---- The run's state on the instrument (cmd 56): the FS-1 streams nothing in Fast Mode, so its point count is read once
    // a second; a normal run's points stream, and the poll (every 5 s) only notices that the instrument ended it ----

    /// <summary>The FS-1 keeps at most this many points per run (WtApp.h MaxDynData) and ends the run once it has them.</summary>
    private const int MaxRunPoints = 150000;

    private readonly DispatcherQueueTimer _fastTimer;
    private readonly Queue<(DateTime At, int Points)> _fastSamples = new();
    private bool _fastPollBusy;

    private void StartRunPoll()
    {
        _fastSamples.Clear();
        if (_runFastMode)
        {
            RunProgressText = "Acquiring…";
            _coordinator.ReportFastModeProgress(RunProgressText);
        }
        _fastTimer.Interval = TimeSpan.FromSeconds(_runFastMode ? 1 : 5);
        _fastTimer.Start();
    }

    private void StopFastProgress()
    {
        _fastTimer.Stop();
        RunProgressText = string.Empty;
        _coordinator.ReportFastModeProgress(null);
    }

    /// <summary>Shows how a Fast Mode run is going: the points the instrument holds, how fast they come, and when its store
    /// fills. Once the instrument has ended a run by itself (its store full, or its own AutoSave limit), the run loads as at
    /// Stop.</summary>
    private async Task PollFastModeAsync()
    {
        if (!IsRunning || _stopping) { StopFastProgress(); return; }
        if (_fastPollBusy || _resuming) return;   // a dropped connection is being handled
        _fastPollBusy = true;
        try
        {
            var st = await _api.GetDynamicStatusAsync();
            if (st is null || !IsRunning || _stopping || _resuming) return;
            if (_runFastMode)
            {
                var now = DateTime.UtcNow;
                PointCount = st.PointCount;
                _fastSamples.Enqueue((now, st.PointCount));
                while (_fastSamples.Count > 2 && now - _fastSamples.Peek().At > TimeSpan.FromSeconds(5)) _fastSamples.Dequeue();
                var (at, points) = _fastSamples.Peek();
                double secs = (now - at).TotalSeconds;
                double rate = secs >= 0.5 ? (st.PointCount - points) / secs : 0;
                RunProgressText = FastProgressText(st.PointCount, rate, now - _startedUtc);
                _coordinator.ReportFastModeProgress(RunProgressText);
            }
            if (!st.Acquiring && StopCommand.CanExecute(null))
            {
                _endNote = st.PointCount >= MaxRunPoints
                    ? $"The instrument stopped at its limit of {MaxRunPoints:N0} points per run."
                    : "The instrument ended the run.";
                AppLog.Info($"Real Time{(_runFastMode ? " (Fast Mode)" : "")}: the instrument ended the run by itself after {st.PointCount} points.");
                _ = StopCommand.ExecuteAsync(null);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Fast Mode progress: {ex.Message}");
        }
        finally
        {
            _fastPollBusy = false;
        }
    }

    private static string FastProgressText(int points, double rate, TimeSpan elapsed)
    {
        string text = $"{points:N0} point{(points == 1 ? "" : "s")} in {Clock(elapsed)}";
        if (rate < 1) return text;
        text += $" (about {rate:N0} per second)";
        return points < MaxRunPoints
            ? text + $". The instrument stops at {MaxRunPoints:N0}, in about {Clock(TimeSpan.FromSeconds((MaxRunPoints - points) / rate))}."
            : text + ".";
    }

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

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
        if (_shared.IsMuellerMeasurement)
        {
            _shared.StatusNote = "Mueller matrix measurements are taken in Measure's Single Point, not in Real Time.";
            return;
        }

        // Align first: the pop-up enables Start only once the sample is aligned.
        if (!await _shared.EnsureAlignedAsync("Start")) return;

        _shared.IsBusy = true;
        // Read once: the switch stays live while Start works, and the run, its Zone Average, the views and the log must agree.
        bool fast = FastModeEnabled;
        try
        {
            StatusMessage = string.Empty;

            // Live alignment shares the dynamic engine; stop it before a real measurement.
            await _shared.StopAlignmentIfActiveAsync();

            // High accuracy = the FS-1's Zone Average, for this run; its own setting comes back at Stop. The firmware
            // skips it in Fast Mode, so a Fast Mode run is set to (and logged as) no high accuracy.
            _zone = await HighAccuracyScope.BeginAsync(_api, _shared.HighAccuracy && !fast, dynamic: true);

            if (_shared.AcquisitionTimeSeconds > 0)
                await _api.SetAcquisitionTimeAsync((float)_shared.AcquisitionTimeSeconds);
            // A refused model would leave the one loaded before, and the run's results would read as this model's.
            if (_shared.SelectedModel is { Index: >= 0 } model && !await _api.SetModelAsync(model.Index))
            {
                StatusMessage = _api.ConnectionState == FsConnectionState.Connected
                    ? $"The instrument refused the model \"{model.Name}\", so Real Time didn't start."
                    : "The connection dropped while starting Real Time.";
                return;
            }
            // The history's description of the run, as it starts (the panel may be changed while it runs; Fast Mode's below).
            _runDetail = _shared.MeasurementLogDetail(_zone?.Dynamic == true);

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
                    return;
                }

                _coordinator.SetDynamicGrid(wls);                        // live rebuild maps W{i} -> these nm
                AppServices.Instrument.ConfigureSimulatedDynamic(frames); // the simulator replays them
            }
            else
            {
                // The wavelength grid / lineshapes, so the live stream (no nm values) can be rebuilt into a dataset in
                // memory: the instrument's own from this connection, or one measurement now.
                await _coordinator.CaptureDynamicGridAsync();
            }

            // Open the streaming (4001) socket and WAIT until it is connected: before Start Dynamic, so the first points
            // aren't missed, and before Fast Mode, because Stop Dynamic can't disarm an armed Fast Mode when nothing is
            // acquiring. (The sessions that ended right after Start were fs-1 crashing at Start Dynamic in a process no
            // web page had visited, firmware 9.09 and earlier, not a late 4001 connect.) The FS-1 sends nothing on 4001
            // until a normal run starts, and nothing at all in Fast Mode (DynMeas.cpp: if(!FastMode) SendAsyncData()).
            if (!await _api.StartDataStreamAsync())
            {
                StatusMessage = _api.ConnectionState == FsConnectionState.Connected
                    ? "The instrument's data stream (port 4001) didn't connect, so Real Time didn't start. Press Start to try again."
                    : "The connection dropped while starting Real Time.";
                return;
            }

            // Fast Mode (cmd 67), just before Start Dynamic: it clears when the run ends, so it is re-sent each run.
            // The FS-API recommends a few-second settle before starting, to minimize drift. Scans only the selected
            // wavelengths, with no full analyzer/polarizer sweep.
            _runFastMode = fast;
            if (fast)
            {
                // The list from the instrument's grid just captured: its LED numbers, without the LEDs it is set to skip.
                // cmd 67 takes LED numbers below the instrument's LED count: a larger count makes the FS-1 skip the
                // numbers, which it then reads as the next command's header and closes the session.
                if (!AppServices.Instrument.UseSimulation) RefreshFastWavelengths();
                int leds = _api.Api2Info?.LedCount ?? 8;
                var listed = FastWavelengths.Where(w => w.Index < leds).ToList();
                var idx = listed.Where(w => w.Selected).Select(w => w.Index).ToArray();
                if (idx.Length == 0 && listed.Count > 0) idx = new[] { listed[Math.Min(1, listed.Count - 1)].Index };
                if (idx.Length == 0) idx = new[] { 0 }; // must scan at least one wavelength
                if (!await _api.SetFastModeAsync(FastNoDarkCorrection, FastAcqTimeIndex, FastGainIndex, idx))
                {
                    StatusMessage = "The instrument didn't accept the Fast Mode settings, so Real Time didn't start.";
                    return;
                }
                _runDetail = FastModeLogDetail(idx);
                await Task.Delay(2500);
            }

            // Recording starts just before Start Dynamic: the last run's points go now (nothing streams before cmd 17, and
            // a point that arrives before capturing is set would be dropped).
            _coordinator.BeginDynamic(fastMode: fast && !AppServices.Instrument.UseSimulation);
            PointCount = 0;
            _endNote = null;
            _runControlSupported = _api.ControlSupported;

            if (await _api.StartDynamicAsync())
            {
                _startedUtc = DateTime.UtcNow;
                IsRunning = true;
                IsPaused = false;
                _api.CarryRun = true;   // a reconnect that resumes the claim leaves this run going
                // The claim this run started under (firmware 9.10): at Stop, a count risen by more than one means another
                // program held the instrument meanwhile.
                _runClaim = _api.ControlState is { } claim ? (claim.BootId, claim.Epoch) : null;
                if (!AppServices.Instrument.UseSimulation) StartRunPoll();
                AppLog.Info($"Real Time: started{(_runFastMode ? " (Fast Mode)" : "")}{(_zone?.Dynamic == true ? " with high accuracy (Zone Average)" : "")}.");
                // The last measurement leaves the screen now (map, series, spectra, fit results), once the run has really
                // started. The FS-1 answers cmd 17 before its first point, and the recording isn't touched by the clear.
                AppServices.Analysis.ClearForNewMeasurement();
            }
            else
            {
                StatusMessage = _api.ConnectionState == FsConnectionState.Connected
                    ? "The instrument didn't start Real Time (it answered busy)."
                    : "The connection dropped while starting Real Time.";
                // No wavelengths = Fast Mode off (the FS-1 answers 1); Stop Dynamic only stops a running acquisition.
                if (_runFastMode) await _api.SetFastModeAsync(false, 0, 0, Array.Empty<int>());
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Start failed: {ex.Message}";
        }
        finally
        {
            if (!IsRunning)   // it never started: undo what Start set up
            {
                bool wasCapturing = _coordinator.IsCapturing;
                _coordinator.EndDynamicCapture();   // the views leave live mode; stray stream points are ignored
                if (wasCapturing) AppServices.Analysis.RaiseDynamicViewsRefresh();   // and redraw what is still loaded
                await _api.StopDataStreamAsync();
                await EndZoneAsync();
                _shared.IsBusy = false;
            }
            // While it runs, IsBusy stays set, so nothing else reaches the instrument (Measure, the stage, Align Sample,
            // the Fast Mode list's measurement); Stop clears it once the series is loaded.
            NotifyCanExecuteChanged();
        }
    }

    /// <summary>The run used Fast Mode (no 4001 stream, no Zone Average, no trigger).</summary>
    private bool _runFastMode;

    /// <summary>The history entry's description of the run, taken at Start.</summary>
    private string _runDetail = string.Empty;

    /// <summary>Fast Mode acquisition times (ms), by <see cref="FastAcqTimeIndex"/>.</summary>
    private static readonly double[] FastAcqMs = { 2.5, 1.3, 0.8, 0.5, 0.4 };

    /// <summary>A Fast Mode run's description for the history: its acquisition time and the LEDs it scans (<paramref name="leds"/>,
    /// as sent); never high accuracy (the firmware skips Zone Average in Fast Mode).</summary>
    private string FastModeLogDetail(int[] leds)
    {
        string ms = FastAcqTimeIndex is >= 0 and < 5 ? FastAcqMs[FastAcqTimeIndex].ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) : "?";
        var names = leds.Select(i => FastWavelengths.FirstOrDefault(w => w.Index == i)?.Label ?? $"LED {i}");
        return _shared.MeasurementLogDetail("Ellipsometry", $"Fast Mode {ms} ms ({string.Join(", ", names)})", highAccuracy: false);
    }

    /// <summary>The run's high accuracy (Zone Average) setting, until Stop puts the instrument's own back.</summary>
    private HighAccuracyScope? _zone;

    private async Task EndZoneAsync()
    {
        if (_zone is not { } zone) return;
        _zone = null;
        await zone.EndAsync();
    }

    private bool CanStart() => _shared.IsConnected && !_shared.IsBusy && !IsRunning && !_shared.CalibrationRequiredNow;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        // Once only: a connection drop raised inside the first await below auto-stops the run (MeasurementViewModel), and
        // the command doesn't count as executing until this method first yields.
        if (_stopping) return;
        _stopping = true;
        StopFastProgress();
        _api.CarryRun = false;       // from now on a reconnect's handshake stops the run too
        NotifyCanExecuteChanged();   // Pause and Trigger too
        MeasurementLogEntry? logged = null;
        try
        {
            try
            {
                // The FS-1 answers Stop once the point in progress ends: with long times or high accuracy, a while.
                _shared.BusyText = "Stopping: finishing the current point…";
                // Stop first, then close the stream, as live alignment does: points pushed until Stop still arrive.
                await StopRunAsync();
                await _api.StopDataStreamAsync();
                AppLog.Info($"Real Time: stopped after {_coordinator.Dynamic.Count} streamed point{(_coordinator.Dynamic.Count == 1 ? "" : "s")}.");
            }
            catch (Exception ex)
            {
                StatusMessage = $"Stop failed: {ex.Message}";
            }
            finally
            {
                _coordinator.EndDynamicCapture();
                _coordinator.IsLoadingRun = true;   // the tile stays on this run's view until it is loaded
                IsRunning = false;
                IsPaused = false;
                NotifyCanExecuteChanged();
                AppServices.Analysis.RaiseDynamicViewsRefresh();   // the views show "Loading the run…" meanwhile
            }

            // The instrument closed the session (at Stop, or earlier in the run): reconnect to fetch the run, or wait for
            // the automatic reconnect that "Connect on startup" (or control held) may have begun. Not after a Disconnect
            // (at any point since the connection came up), nor once the instrument software restarted (the run went with it).
            if (!AppServices.Instrument.UseSimulation && _endNote is null && !_shared.DisconnectedByUser
                && (_api.ConnectionState == FsConnectionState.Error || _shared.IsReconnecting))
            {
                AppLog.Warn("Real Time: the instrument closed the connection during the run or at Stop; reconnecting to fetch the run.");
                _shared.BusyText = "The instrument closed the connection. Reconnecting…";
                if (!await _shared.ReconnectAfterDropAsync())
                    StatusMessage = "The instrument closed the connection and didn't come back. What streamed is loaded; press Connect to reconnect.";
                else
                    await StopRunAsync();   // a resumed claim skips the handshake's Stop: the run may still be going
            }
            // The instrument's own Zone Average comes back (over the new session after a reconnect: the setting outlives it).
            await EndZoneAsync();

            // The series loads into Analysis on Stop (no manual step): the streamed points, or the whole run in one
            // transfer (cmd 46) when the instrument holds more than streamed: nothing streams in Fast Mode, and a stream
            // that broke off (or a session that dropped mid-run) missed the rest.
            int streamed = _coordinator.Dynamic.Count;
            // Another program claimed the instrument while this one was away (the claim count rose by more than this
            // program's own reclaim, with the same instrument software running): the run it holds may be that program's.
            bool otherClaimed = _runClaim is { } rc && _api.ControlState is { } cs && cs.BootId == rc.BootId && cs.Epoch > rc.Epoch + 1;
            if (otherClaimed)
            {
                AppLog.Warn("Real Time: another program claimed the instrument while the connection was lost; only the streamed points load.");
                _endNote ??= "Another program used the instrument while the connection was lost, so only the points that streamed here are loaded.";
            }
            int? onInstrument = _api.ConnectionState == FsConnectionState.Connected && !otherClaimed
                ? (await _api.GetDynamicStatusAsync())?.PointCount
                : null;
            // Also when the grid was only inferred from the LED labels: the instrument's copy has the measured peaks and
            // lineshapes.
            bool fromInstrument = !otherClaimed && (streamed == 0 || onInstrument > streamed || (!_coordinator.HasExactGrid && onInstrument > 0));
            bool loaded = false;
            if ((onInstrument == 0 || otherClaimed) && streamed == 0)
            {
                if (!otherClaimed) StatusMessage = "No points were measured.";   // stopped before the first point
            }
            else
            {
                _shared.BusyText = fromInstrument && onInstrument > 0
                    ? $"Transferring {onInstrument:N0} point{(onInstrument == 1 ? "" : "s")} from the instrument…"
                    : "Loading the run…";
                loaded = await LoadDynamicSafeAsync(preferInstrument: fromInstrument && streamed > 0, allowInstrument: !otherClaimed);
                await AppServices.Analysis.WhenDataLoadedAsync();   // a run that arrived during a fit loads once it has stopped
                if (fromInstrument) PointCount = Math.Max(AppServices.Analysis.DynamicPointCount, streamed);
            }
            // Firmware 9.09 and earlier measured this run: its dynamic engine is there, so live alignment may start again.
            if (!_runControlSupported && _endNote is null && (streamed > 0 || onInstrument > 0)) _shared.NoteDynamicEngine(missing: false);
            _coordinator.IsLoadingRun = false;
            AppServices.Analysis.RaiseDynamicViewsRefresh();   // the views redraw from the loaded run (or say there is none)

            // Every run with spectra is kept in the measurement history (no "save data" step to forget): the series, or one
            // point as a single measurement. A model-driven stream carries only the fit parameters (the spectra come from the
            // instrument's copy of the run): without that copy the run can't be kept.
            try
            {
                _shared.BusyText = "Saving the run to the history…";
                var session = AppServices.Analysis;
                string detail = _runDetail;   // as the run started
                var bytes = await session.BuildDynamicSaveBytesAsync();
                if (bytes is { Length: > 0 })
                    logged = await _shared.LogMeasurementAsync(bytes, "Real Time", $"{PointCount} points  ·  {detail}");
                else if (loaded && session is { CurrentDynamic: null, MeasuredData: { Wavelengths.Length: > 0 } one })
                    logged = await _shared.LogMeasurementAsync(System.Text.Encoding.UTF8.GetBytes(FilmSenseStudio.Analysis.DataWriter.ToFilmSenseData(one)),
                        "Real Time", $"1 point  ·  {detail}");
                else if (loaded)
                    StatusMessage = "The run's parameters are loaded, but without its spectra the run isn't kept in the history and can't be saved.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not log the series: {ex.Message}";
            }
            if (_endNote is { } note) StatusMessage = note;   // why the run ended comes before what followed from it
        }
        finally
        {
            if (_coordinator.IsLoadingRun)
            {
                _coordinator.IsLoadingRun = false;
                AppServices.Analysis.RaiseDynamicViewsRefresh();
            }
            _shared.BusyText = null;
            _shared.IsBusy = false;   // set by Start for the whole run: nothing else reaches the instrument until now
            _stopping = false;
            NotifyCanExecuteChanged();
        }
        await _shared.PromptNameAsync(logged);   // "Name file at measurement time"
    }

    /// <summary>Stop is under way (it ends the run, then loads it): nothing else may stop, pause or trigger meanwhile.</summary>
    private bool _stopping;

    private bool CanStop() => IsRunning && !_stopping;

    /// <summary>Stop Dynamic (cmd 21); firmware 9.10 answers 5 when the run didn't stop within its limit.</summary>
    private async Task StopRunAsync()
    {
        if (await _api.StopDynamicAsync() == FsStopResult.NotStoppedInTime)
            StatusMessage = "The instrument didn't stop in time (it may still be acquiring).";
    }

    /// <summary>Start Dynamic answered OK (UTC).</summary>
    private DateTime _startedUtc;

    /// <summary>The firmware had the control claim when the run started (a drop clears what the connection knew).</summary>
    private bool _runControlSupported;

    /// <summary>Why the run ended (the instrument software restarted); Stop shows it last.</summary>
    private string? _endNote;

    /// <summary>The instrument software start and the claim count the run began under (null without the control claim).</summary>
    private (uint BootId, uint Epoch)? _runClaim;

    /// <summary>A drop during the run is being handled (waiting to resume it, or stopping it).</summary>
    private bool _resuming;

    /// <summary>
    /// The connection dropped during the run (MeasurementViewModel). With control held, the instrument keeps the run and
    /// the claim for the lease: wait for the reconnect, and if the run is still going, reopen the stream and carry on (Stop
    /// fetches the points missed meanwhile: cmd 56 vs streamed, then cmd 46). Otherwise Stop, which loads what arrived.
    /// </summary>
    internal async Task OnConnectionLostAsync()
    {
        if (_resuming || _stopping || !IsRunning) return;
        _resuming = true;
        try
        {
            // Firmware 9.09 and earlier crash at Start Dynamic when no web page has opened since power-up: the stream ends
            // at once and the command socket dies with it. Live alignment would do the same: it stays off there for now.
            if (!_runControlSupported && _api.ConnectionState == FsConnectionState.Error && StreamEndedAtStart)
            {
                _endNote = RestartNote(atStart: true);
                _shared.NoteDynamicEngine(missing: true);
            }

            if (_endNote is null && _api.ControlResumableUntil is not null && !_shared.DisconnectedByUser)
            {
                _shared.BusyText = "The connection dropped. Reconnecting…";
                bool goesOn = false;
                try
                {
                    goesOn = await _shared.ReconnectAfterDropAsync() && IsRunning && !_stopping && _api.HoldsControl
                             && (await _api.GetStateAsync())?.Flags.HasFlag(FsStateFlags.DynamicAcquiring) == true
                             && !_stopping && await ReopenStreamAsync();
                }
                catch (Exception ex) { AppLog.Error("Real Time: carrying the run on after the reconnect failed", ex); }
                if (!_stopping) _shared.BusyText = null;
                if (goesOn)
                {
                    AppLog.Info("Real Time: reconnected, and the run is still going: it goes on.");
                    return;
                }
            }
            if (IsRunning && StopCommand.CanExecute(null)) StopCommand.Execute(null);
        }
        finally
        {
            _resuming = false;
        }
    }

    private async Task<bool> ReopenStreamAsync()
    {
        try { return await _api.StartDataStreamAsync(); }
        catch (Exception ex)
        {
            AppLog.Warn($"Real Time: the data stream didn't reopen: {ex.Message}");
            return false;
        }
    }

    /// <summary>The instrument cut the data stream while the connection is fine (a stalled send, say): reopen it so the
    /// live points go on. Stop fetches the points missed meanwhile (cmd 56 vs streamed, then cmd 46).</summary>
    private async Task ReopenEndedStreamAsync()
    {
        if (!IsRunning || _stopping || _resuming || _shared.IsReconnecting) return;
        AppLog.Warn("Real Time: the data stream ended while the connection is up; reopening it.");
        if (await ReopenStreamAsync()) AppLog.Info("Real Time: the data stream is open again.");
    }

    /// <summary>The data stream ended within 1 s of Start Dynamic's OK.</summary>
    private bool StreamEndedAtStart => _api.DataStreamEndedUtc is { } ended && ended <= _startedUtc.AddSeconds(1);

    private string RestartNote(bool atStart)
    {
        string note = atStart
            ? "The instrument software restarted when Real Time started."
            : "The instrument software restarted during the run.";
        if (!_runControlSupported) note += " " + _shared.DynamicEngineNote("press Start again");
        return note;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task PauseResumeAsync()
    {
        try
        {
            if (IsPaused)
            {
                if (await _api.ResumeDynamicAsync()) IsPaused = false;
            }
            else
            {
                if (await _api.PauseDynamicAsync()) IsPaused = true;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Pause/Resume failed: {ex.Message}";
        }
    }

    // The FS-1 takes a trigger only while paused (cmd 24 answers 1 otherwise); a Fast Mode run ignores it.
    private bool CanTrigger() => IsRunning && IsPaused && !_runFastMode && !_stopping;

    [RelayCommand(CanExecute = nameof(CanTrigger))]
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

    /// <param name="preferInstrument">The instrument's copy of the run first (the session dropped mid-run, so the stream
    /// may have stopped before the run did).</param>
    /// <returns>The run was loaded into Analysis.</returns>
    private async Task<bool> LoadDynamicSafeAsync(bool preferInstrument = false, bool allowInstrument = true)
    {
        try
        {
            bool ok = await _coordinator.LoadDynamicIntoAnalysisAsync(preferInstrument, allowInstrument);
            if (!ok)
            {
                // Points may have been captured yet still not assembled (e.g. an empty parameter stream);
                // never claim "no data" when points exist. (A model-driven run that streams only fit parameters
                // loads the instrument's copy, or else a parameters-only series, so this branch is the genuine-nothing case.)
                int n = _coordinator.Dynamic.Count;
                StatusMessage = n > 0
                    ? $"Captured {n} points, but they carried no usable parameters to load — see the log."
                    : "No dynamic data was returned to load.";
            }
            return ok;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Load into Analysis failed: {ex.Message}";
            return false;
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
        TriggerCommand.NotifyCanExecuteChanged();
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
