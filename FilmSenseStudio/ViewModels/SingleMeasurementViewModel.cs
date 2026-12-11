using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// The Single Point and Mueller matrix measurements (Measure's Single Point recipe starts them): align, measure, load the
/// data into Analysis and keep it in the history.
/// </summary>
public sealed partial class SingleMeasurementViewModel : ObservableObject
{
    private readonly MeasurementViewModel _shared;
    private readonly MeasurementCoordinator _coordinator;

    public SingleMeasurementViewModel(MeasurementViewModel shared, MeasurementCoordinator coordinator)
    {
        _shared = shared;
        _coordinator = coordinator;
    }

    /// <summary>
    /// One measurement: align (with a mapping stage, its Z auto-align; otherwise the pop-up), measure with this time
    /// and high accuracy, load it into Analysis and keep it in the history. Map mode's Single Point recipe measures here too.
    /// </summary>
    /// <param name="detail">The history entry's description, given whether the measurement was high accuracy; taken as the
    /// measurement starts (the panel may be changed while it measures).</param>
    /// <param name="aligned">The caller has aligned already (it clears the screen only once the measurement goes ahead);
    /// otherwise the last data leaves the screen here, once aligned.</param>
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
        if (!aligned)
        {
            if (!await _shared.EnsureAlignedAsync("Measure")) return;
            AppServices.Analysis.ClearForNewMeasurement();   // the last data leaves the screen now
        }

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
            string logDetail = detail(zone.Single);   // what is measured, before the panel can change
            string? plateNote = await PlateLeftOutAsync(_shared.Api);
            if (plateNote is not null) logDetail += "  ·  Waveplate not in the model";

            // Always loads the newly measured data into the Analysis window.
            var result = await _coordinator.AcquireSingleAsync(_shared.SelectedModel?.Index, seconds);

            _shared.UpdateAlignmentFromParameters(result.Parameters);
            if (result.DataBytes is not { Length: > 0 }) _shared.StatusNote = "The measurement failed: the instrument returned no data.";
            else if (plateNote is not null) _shared.StatusNote = plateNote;

            // Every measurement is kept in the measurement history (no "save data" step to forget).
            logged = await _shared.LogMeasurementAsync(result.DataBytes, "Single Point", logDetail);
        }
        catch (Exception ex)
        {
            _shared.StatusNote = $"Measurement failed: {ex.Message}";
        }
        finally
        {
            if (zone is not null) await zone.EndAsync();
            _shared.IsBusy = false;
        }

        // "Name file at measurement time": ask for its name now that the data is captured.
        await _shared.PromptNameAsync(logged);
    }

    /// <summary>
    /// A Mueller matrix measurement: align (reflection only; straight-through has no sample surface to align on), then the
    /// instrument measures at each of its calibrated polarizer positions for <paramref name="seconds"/>; the matrix is solved
    /// here, shown on the Graphs panel's Mueller tab and kept in the history. On an instrument with the source waveplate
    /// rotator (firmware 9.15) it is a plate run: the polarizer at −90°, −45°, 0° and +45° at the plate calibration's two
    /// default orientations (the instrument's defaults), whose incident states span all four Stokes components, so all 16
    /// elements are solved; without a valid plate calibration it says so and points to the straight-through calibration. In
    /// reflection, firmware 9.16 (the plate-mode model) gives the run in the sample's frame (cmd 170 flags bit 1), which needs the
    /// System Calibration made with the source waveplate: without one it says so and points to System Calibration. A
    /// reflection measurement also loads its N, C, S as the measured data (Auto-Fit as after Single Point); straight-through
    /// shows only the matrix. <paramref name="afterClear"/> runs once the last data has left the screen (Map mode loads its
    /// recipe's model there). <paramref name="ct"/> (Cancel) aborts the run.
    /// </summary>
    internal async Task MeasureMuellerAsync(double seconds, bool straightThrough, string detail, CancellationToken ct,
        Action? afterClear = null)
    {
        var api = _shared.Api;
        if (api.Api2Info is not { HasPolarizerMotor: true } info || !info.Supports(170) || !info.Supports(171))
        {
            _shared.StatusNote = "Mueller matrix measurements need instrument firmware 9.12 or later and a polarizer motor.";
            return;
        }
        if (!(seconds > 0 && seconds <= 60))
        {
            _shared.StatusNote = "Set a time of 60 s or less: it is the time at each polarizer position.";
            return;
        }
        // With the source waveplate rotator every run is a plate run, which needs the plate's calibration: say so before
        // anything moves. In reflection, firmware with the plate-mode model (9.16, cmd 100 bit 6) turns the run's states into the
        // sample's frame (cmd 170 flags bit 1) with the System Calibration made with the source waveplate, which it then needs.
        bool plate = info.HasSourceWaveplate;
        bool reflectionFrame = plate && !straightThrough && info.HasPlateModeModel;
        if (plate && info.Supports(173) && await api.GetWaveplateAsync() is { } wp)
        {
            if (!wp.Ready)
            {
                _shared.StatusNote = Calibration.WaveplateCalibrationRunner.NotReadyText(wp);
                return;
            }
            if (reflectionFrame && wp.PlateMode is { SystemCalibrationLoaded: false })
            {
                _shared.StatusNote = Calibration.WaveplateCalibrationRunner.NoPlateSystemCalText(wp);
                return;
            }
        }
        if (AppServices.Instrument.UseSimulation)
            AppServices.Instrument.ConfigureSimulatedMueller(SimulatedMuellerSample(straightThrough,
                await api.GetLedLineshapesAsync() ?? FsLedDefaults.Fs8Table));   // the simulator's own LEDs

        if (!straightThrough && !await _shared.EnsureAlignedAsync("Measure")) return;
        if (ct.IsCancellationRequested) return;
        AppServices.Analysis.ClearForNewMeasurement();   // the last data leaves the screen now
        await AppServices.Analysis.WhenDataLoadedAsync();   // after a running fit has stopped (a model loaded next is refused under it)
        afterClear?.Invoke();

        MeasurementLogEntry? logged = null;
        _shared.IsBusy = true;
        _shared.BusyText = "Mueller matrix: homing the polarizer…";
        try
        {
            await _shared.StopAlignmentIfActiveAsync();
            // The API calls never take ct: a cancelled read would drop the connection. Cancel is an Abort.
            FsApiStatus started;
            string? reason = null;
            if (plate)
            {
                // masks 0: the instrument's defaults; in reflection (firmware 9.16) the sample's frame
                var r = await api.StartMuellerPlateRunAsync(seconds, reflection: reflectionFrame);
                started = r.Status;
                reason = r.Value;
            }
            else started = await api.StartMuellerAsync(seconds);
            if (started != FsApiStatus.Ok)
            {
                _shared.StatusNote = started switch
                {
                    FsApiStatus.Busy => "The instrument is busy: the Mueller matrix measurement didn't start.",
                    // A plate run is refused when the plate isn't calibrated or its position is unknown, or (in reflection) when there
                    // is no System Calibration made with the source waveplate: why, and what to do.
                    FsApiStatus.NotSupported when plate => await PlateRefusalTextAsync(api, reason, reflectionFrame),
                    _ => $"The Mueller matrix measurement didn't start ({started})." + (reason is { Length: > 0 } ? $" {reason}" : ""),
                };
                return;
            }

            // The run goes on on the instrument through a dropped connection, and keeps its result: reconnect and poll on (cmd 171
            // only reads). It is given up when the reconnect fails, the instrument software restarted (it knows no run), or
            // it runs far longer than its positions need.
            FsMuellerStatus? status = null;
            bool aborted = false, reconnected = false, lost = false, restarted = false, overdue = false;
            var startedUtc = DateTime.UtcNow;
            for (int misses = 0; misses < 20;)
            {
                if (ct.IsCancellationRequested && !aborted)
                {
                    aborted = true;
                    _shared.BusyText = "Cancelling…";
                    await api.AbortAsync();
                }
                await Task.Delay(500);
                if (!_shared.IsConnected)
                {
                    _shared.BusyText = "The connection dropped. Reconnecting…";
                    if (_shared.DisconnectedByUser || !await _shared.ReconnectAfterDropAsync())
                    {
                        lost = true;
                        break;
                    }
                    reconnected = true;
                    if (aborted)
                    {
                        _shared.BusyText = "Cancelling…";
                        await api.AbortAsync();   // again: the Cancel's Abort may have gone with the connection
                    }
                    continue;
                }
                var s = await api.GetMuellerAsync();
                if (s is null)
                {
                    misses++;
                    continue;
                }
                misses = 0;
                if (s.State == FsMuellerState.None && reconnected)
                {
                    restarted = true;
                    break;
                }
                status = s;
                if (s.State != FsMuellerState.Running) break;
                // Each position's time plus its moves (polarizer, plate), with room for the homing and a slow move.
                if (s.Positions > 0 && DateTime.UtcNow - startedUtc > TimeSpan.FromSeconds(s.Positions * (seconds + 20) + 120))
                {
                    overdue = true;
                    break;
                }
                if (!aborted) _shared.BusyText = $"Mueller matrix: position {Math.Min(s.PositionsDone + 1, s.Positions)} of {s.Positions}…";
            }

            if (status is not { State: FsMuellerState.Done, Data: { } raw })
            {
                _shared.StatusNote =
                    restarted ? "The instrument software restarted during the Mueller matrix measurement, so the measurement was lost."
                    : lost ? "The connection was lost during the Mueller matrix measurement, so its result can't be fetched (the instrument " +
                             "may still be measuring). Once it has finished, measure again."
                    : overdue ? "The Mueller matrix measurement is taking far longer than its positions need: FS Studio stopped " +
                                "waiting for it (the instrument may still be measuring)."
                    : status?.State switch
                    {
                        FsMuellerState.Cancelled => "The Mueller matrix measurement was cancelled.",
                        FsMuellerState.Failed => "The Mueller matrix measurement failed" + (string.IsNullOrEmpty(status.Message) ? "." : $": {status.Message}"),
                        _ => "The Mueller matrix measurement didn't finish: the instrument stopped answering (it may still be measuring).",
                    };
                return;
            }

            // No position could be used: there is no matrix to show (empty plots said nothing was wrong; an FS-300 user,
            // 2026-12-09). With no light at all the instrument reports every position as unusable.
            if (raw.Positions.Count > 0 && raw.Positions.All(p => p.Overload))
            {
                bool dark = raw.Positions.All(p => !(p.Intensity > 0));
                _shared.StatusNote = "The Mueller matrix measurement failed: " +
                    (dark ? "no light reached the detector at any polarizer position. "
                          : "no polarizer position could be used (overloaded, too little light or too noisy). ") +
                    (straightThrough
                        ? "Check that the source and detector units face each other straight-through, or clear Straight-through to measure a sample in reflection."
                        : "Check that the sample is under the beam and aligned.");
                return;
            }

            // In reflection the measurement is also N, C, S (its isotropic sample, as High accuracy measures it), analyzed as a Single Point
            // measurement's data are: at the angle its data files report (firmware 9.14 sends it: the calibrated angle, with
            // the angle detector's tilt correction where there is one; before, its nominal angle, cmd 42) with its LEDs'
            // lineshapes. The lineshapes (cmd 42, the same in either geometry) are also the element models' LED bandwidth.
            var notes = new List<string>();
            // A finished run can still carry the instrument's message (firmware 9.17: the plate's move back to the park failed).
            if (!string.IsNullOrEmpty(status.Message)) notes.Add(status.Message);
            double aoi = double.NaN;
            if (!straightThrough)
            {
                aoi = raw.AngleOfIncidence;
                if (!double.IsFinite(aoi))
                {
                    aoi = await api.GetNominalAoiAsync() ?? MuellerFile.NominalAngle;
                    notes.Add($"N, C and S are at the instrument's nominal angle, {aoi:0.00}°: firmware 9.14 reports the measurement's own angle.");
                }
            }
            var shapes = MatchLineshapes(raw.Wavelengths, await api.GetLedLineshapesAsync());
            var data = MuellerData.Solve(raw, straightThrough ? MuellerGeometry.StraightThrough : MuellerGeometry.Reflection,
                DateTime.Now, info.Serial, info.Firmware, aoi, shapes);
            if (!straightThrough && Enumerable.Range(0, data.Wavelengths.Length).Any(m => data.Isotropic[m].IsValid && shapes?[m] is null))
                notes.Add("The instrument didn't give every LED's lineshape: the fit runs without the LED bandwidth correction.");
            else if (straightThrough && Enumerable.Range(0, data.Wavelengths.Length).Any(m => double.IsFinite(data.Element(m, 0, 0)) && shapes?[m] is null))
                notes.Add("The instrument didn't give every LED's lineshape: the element model's LED bandwidth uses the factory FS-8 band at those LEDs.");
            AppServices.Analysis.LoadMueller(data, "Measurement");   // as Single Point labels its data
            logged = await _shared.LogMeasurementAsync(MuellerFile.WriteBytes(data), "Mueller Matrix", detail);
            int overloads = raw.Positions.Count(p => p.Overload);
            // Why the instrument had no MM calibration for it (a plate run's brightness is the plate calibration's).
            if (!raw.MmCalibrated && !raw.PlateRun) notes.Insert(0, raw.Calibration);
            if (overloads > 0)
                notes.Add($"{overloads} of {raw.Positions.Count} {(raw.PlateRun ? "positions" : "polarizer positions")} couldn't be used " +
                          "(overloaded, too little light or too noisy) and were left out.");
            if (plate)
            {
                // A plate run solves all 16 elements wherever the incident states span all four Stokes components, and leaves
                // the other LEDs unsolved (MuellerData.Solve).
                if (!raw.PlateRun)
                    notes.Add("The instrument didn't report this as a source waveplate run.");
                // The run's own frame (cmd 171, firmware 9.16): in reflection, the sample's frame unless the firmware predates it.
                if (!straightThrough && raw.PlateRun && !raw.ReflectionFrame)
                    notes.Add("The instrument gave this source waveplate run in the straight-through calibration's frame (firmware 9.16 " +
                              "and later turn it into the sample's frame), so in reflection the matrix keeps the source and detector arms' small rotations.");
                if (data.TooFewPositions() is { Count: > 0 } few)
                    notes.Add("Not solved at " + string.Join(", ", few.Select(m => $"{data.Wavelengths[m]:0} nm")) +
                              ": too few usable positions for all 16 elements.");
                if (data.PoorlyConditionedText() is { } poor) notes.Add(poor);
            }
            if (notes.Count > 0) _shared.StatusNote = string.Join("  ", notes);

            // Auto-Fit, as after a Single Point measurement: the Analysis model is fit to the measurement (once loaded: a fit
            // that ran when the matrix arrived stops first). In reflection only: a straight-through measurement is as often of
            // the instrument itself (air, a waveplate) as of a sample the layer model describes, so its fit is the user's to start.
            var session = AppServices.Analysis;
            await session.WhenDataLoadedAsync();
            if (AnalysisSettings.Current.AutoFit && !straightThrough && session.MeasuredIsMuellerNcs && (session.Model?.Layers.Count ?? 0) > 0)
            {
                _shared.BusyText = "Fitting…";
                try
                {
                    await session.FitAsync(session.VisibleRangeMin, session.VisibleRangeMax);
                }
                catch (Exception ex)
                {
                    AppLog.Error("Auto-Fit after a Mueller matrix measurement failed", ex);   // best-effort, as after Single Point
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Mueller matrix measurement failed", ex);
            _shared.StatusNote = $"The Mueller matrix measurement failed: {ex.Message}";
        }
        finally
        {
            _shared.BusyText = null;
            _shared.IsBusy = false;
        }

        await _shared.PromptNameAsync(logged);
    }

    /// <summary>Why the instrument refused a plate run: the rotator's state (cmd 173) says which (not calibrated, position
    /// unknown, or in reflection no System Calibration made with the source waveplate) and the note points to the straight-through
    /// calibration or to System Calibration; else the instrument's own reason.</summary>
    private static async Task<string> PlateRefusalTextAsync(IFsApiService api, string? reason, bool reflectionFrame)
    {
        var w = api.Api2Info?.Supports(173) == true ? await api.GetWaveplateAsync() : null;
        if (w is { Ready: false }) return Calibration.WaveplateCalibrationRunner.NotReadyText(w);
        if (reflectionFrame && w?.PlateMode is { SystemCalibrationLoaded: false })
            return Calibration.WaveplateCalibrationRunner.NoPlateSystemCalText(w, reason);
        return "The instrument refused the source waveplate run" + (reason is { Length: > 0 } ? $": {reason}" : ".") +
               " If its plate calibration is missing or old, run its straight-through calibration, with the rotator installed and " +
               $"no sample (air): {Calibration.WaveplateCalibrationRunner.CalibratePath}." +
               (reflectionFrame ? $" A reflection measurement also needs the System Calibration made with the source waveplate: " +
                                  $"{Calibration.SystemCalRunner.CalibratePath}." : "");
    }

    /// <summary>Each LED's lineshape from the instrument's wavelength calibration (cmd 42), matched to the Mueller
    /// measurement's LEDs by peak wavelength (cmd 42 lists only the LEDs a measurement reports); null when none matched.</summary>
    private static LedLineshape?[]? MatchLineshapes(double[] wavelengths, LedLineshape[]? lineshapes)
    {
        if (lineshapes is not { Length: > 0 }) return null;
        var result = new LedLineshape?[wavelengths.Length];
        bool any = false;
        for (int m = 0; m < wavelengths.Length; m++)
        {
            var best = lineshapes.MinBy(l => Math.Abs(l.P - wavelengths[m]));
            if (best is null || !(Math.Abs(best.P - wavelengths[m]) <= 5)) continue;   // LEDs are 50+ nm apart
            result[m] = best;
            any = true;
        }
        return any ? result : null;
    }

    /// <summary>Simulation, at the simulated instrument's LEDs (<paramref name="leds"/>, as its Mueller run reports them):
    /// straight-through, a retarder film (about a quarter wave at 560 nm, fast axis at 30°) averaged over each LED's band, as
    /// an LED measures it; in reflection, an isotropic sample from the Analysis model at 65° (a fixed oxide-on-silicon-like
    /// one without a model).</summary>
    private static double[][,] SimulatedMuellerSample(bool straightThrough, LedLineshape[] leds)
    {
        var result = new double[leds.Length][,];
        if (straightThrough)
        {
            double c2 = Math.Cos(Math.PI / 3), s2 = Math.Sin(Math.PI / 3);
            for (int m = 0; m < leds.Length; m++)
            {
                // The retardance's cosine and sine over the band (the matrix is linear in them).
                var (w, wt) = leds[m].GenerateQuadrature(LedQuadratureDensity.HighAccuracy);
                double cd = 0, sd = 0;
                for (int i = 0; i < w.Length; i++)
                {
                    double d = 2 * Math.PI * 140 / w[i];
                    cd += wt[i] * Math.Cos(d);
                    sd += wt[i] * Math.Sin(d);
                }
                result[m] = new double[,]
                {
                    { 1, 0, 0, 0 },
                    { 0, c2 * c2 + s2 * s2 * cd, c2 * s2 * (1 - cd), -s2 * sd },
                    { 0, c2 * s2 * (1 - cd), s2 * s2 + c2 * c2 * cd, c2 * sd },
                    { 0, s2 * sd, -c2 * sd, cd },
                };
            }
            return result;
        }
        double[]? n = null, c = null, s = null, dop = null;
        try
        {
            // The simulated instrument's LEDs (its Mueller run reports the same ones), with their bandwidths.
            var data = FilmSenseStudio.Analysis.FsDataParser.OpenText(AppServices.Analysis.BuildSimulatedSingleMeasurement(65.0, noise: 0.0));
            if (data is not null && data.Wavelengths.Length == leds.Length)
            {
                n = data.GetData("n", 0);
                c = data.GetData("c", 0);
                s = data.GetData("s", 0);
                dop = data.GetData("dop", 0);
            }
        }
        catch (Exception) { }   // no model: the fixed sample
        for (int m = 0; m < leds.Length; m++)
        {
            double nn = n?[m] ?? 0.55, cc = c?[m] ?? -0.80, ss = s?[m] ?? 0.24, dd = dop?[m] ?? 1;
            var mm = new double[4, 4];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++) mm[i, j] = MuellerData.IsotropicElement(i, j, nn, cc, ss, dd);
            result[m] = mm;
        }
        return result;
    }

    /// <summary>With the source waveplate rotator installed, why an ordinary measurement's N, C and S leave the plate out of the
    /// instrument's model (as if it weren't in the beam: they are wrong by its retardance); null when it is in the model.</summary>
    private static async Task<string?> PlateLeftOutAsync(IFsApiService api)
    {
        if (api.Api2Info is not { HasSourceWaveplate: true } info || !info.Supports(173)
            || await api.GetWaveplateAsync() is not { Present: true } w)
            return null;
        const string leftOut = "this measurement's N, C and S leave the plate out (as if it weren't in the beam).";
        string fix = $" Run its straight-through calibration: {Calibration.WaveplateCalibrationRunner.CalibratePath}.";
        if (!w.PositionKnown) return "The source waveplate's position is unknown, so " + leftOut + fix;
        if (w.PlateMode is null) return "This firmware doesn't model the source waveplate, so " + leftOut + " Firmware 9.16 and later do.";
        if (!w.PlateMode.ModelActive)
            return (w.Calibrated ? "The instrument doesn't include the source waveplate in its model, so " : "The source waveplate isn't calibrated, so ")
                   + leftOut + fix;
        return null;
    }
}
