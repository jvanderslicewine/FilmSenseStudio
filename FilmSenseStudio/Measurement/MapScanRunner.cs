#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Analysis.Mapping;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Measurement;

/// <summary>Where a map run is, for the progress line (<see cref="Index"/> = <see cref="Count"/> once the points are done).</summary>
public sealed record MapRunProgress(int Index, int Count, double X, double Y, string Step, TimeSpan? Remaining);

public sealed class MapRunResult
{
    public MapData? Map { get; set; }
    public int Measured { get; set; }
    /// <summary>"P7 (12.5, −30.0): Z align failed", one per point left out.</summary>
    public List<string> Skipped { get; } = new();
    public bool Stopped { get; set; }
    /// <summary>Why the run ended early, or null.</summary>
    public string? Error { get; set; }
    /// <summary>The camera images (a staging folder for the measurement history), or null.</summary>
    public string? ImagesFolder { get; set; }
    /// <summary>Something the run could not do as the recipe asked (it still ran), or null.</summary>
    public string? Note { get; set; }
    /// <summary>The instrument's answer when the run's first stage read gave no position (NotSupported: it lists a stage it
    /// can't drive), otherwise Ok.</summary>
    public FsApiStatus StageStatus { get; set; } = FsApiStatus.Ok;
    public TimeSpan Elapsed { get; set; }
}

/// <summary>
/// Runs a mapping recipe with FS Studio driving the stage, one point at a time, as the instrument's own scan
/// (TransScanThread) does: move, Z auto-align, measure. A camera image can be kept at each point. Each point
/// goes into a live map in Analysis as it is measured and, with a model that has fit parameters, is fit there.
/// Stop takes effect between steps: a move or an align always finishes first.
/// </summary>
public sealed class MapScanRunner
{
    private readonly IFsApiService _api;
    private readonly AnalysisSession _session;

    public MapScanRunner(IFsApiService api, AnalysisSession session)
    {
        _api = api;
        _session = session;
    }

    /// <param name="noneModelIndex">The instrument's "(none)" model, so it skips its on-board fit; null leaves it.</param>
    /// <param name="simulate">The simulator: each point's data is made from the Analysis model with a gentle thickness bowl.</param>
    public async Task<MapRunResult> RunAsync(MapRecipe recipe, int? noneModelIndex, bool saveImages,
        bool simulate, IProgress<MapRunProgress> progress, CancellationToken ct)
    {
        var result = new MapRunResult();
        var watch = Stopwatch.StartNew();
        var points = ScanPatternGenerator.Generate(recipe);
        int n = points.Count;
        // Instrument calls never take the token: cancelling one mid-reply would desynchronize the socket.
        var none = CancellationToken.None;

        // The instrument must not start its own scan (cmd 13 does when a scan pattern is selected) or fit on board.
        await _api.SetScanPatternAsync(0, none);
        if (noneModelIndex is int m) await _api.SetModelAsync(m, none);
        await _api.SetAcquisitionTimeAsync((float)recipe.AcquisitionTime, none);

        var read = await _api.GetStageResultAsync(none);
        if (read.Value is not { } stage)
        {
            result.StageStatus = read.Status;
            result.Error = read.Status == FsApiStatus.NotSupported
                ? "This instrument has no mapping stage FS Studio can drive (it is disabled or manual)."
                : "The stage position could not be read.";
            return result;
        }

        var (ox, oy) = Origin(recipe, points, stage);
        bool angleDetector = _api.Api2Info?.HasAngleDetector == true;
        var names = new List<string> { MapBuilder.ZHeightName };
        if (angleDetector) names.Add(MapBuilder.AngleDetectorName);
        // The angle each point is analyzed at, last as in the instrument's own maps (MapData.CorrAngleIndex): the
        // instrument corrects every measurement's angle of incidence from its angle detector and writes it in the
        // measurement file.
        if (angleDetector) names.Add(MapData.CorrAngleName);

        if (saveImages && CameraService.Current.IsOpen) result.ImagesFolder = MeasurementLog.NewImagesStaging();

        // High accuracy = the FS-1's Zone Average, for this map only: its own setting comes back at the end.
        var zone = await HighAccuracyScope.BeginAsync(_api, recipe.HighAccuracy, dynamic: false);
        if (zone.Unavailable && recipe.HighAccuracy)
            result.Note = "High accuracy (Zone Average) isn't available on this instrument (it needs firmware 9.02 and a polarizer motor): the map ran without it.";

        MapData? map = null;
        Task pendingFit = Task.CompletedTask;
        bool aligned = false;   // the first Z align of an every-point map starts from the nominal height
        double measuredSeconds = 0;
        int timed = 0;
        string label = $"Map {DateTime.Now:yyyy-MM-dd HH:mm:ss}";

        // Until this map has timed a point, the last map's pace gives the estimate.
        double? priorPace = MapSettings.Current.SecondsPerPoint;
        TimeSpan? Remaining(int i) =>
            timed > 0 ? TimeSpan.FromSeconds(measuredSeconds / timed * (n - i))
            : priorPace is double s ? TimeSpan.FromSeconds(s * (n - i)) : null;
        void Report(int i, double x, double y, string step) =>
            progress.Report(new MapRunProgress(i, n, x, y, step, Remaining(i)));
        string Pt(int i) => $"P{i + 1} ({Mm(points[i].X)}, {Mm(points[i].Y)})";
        string LiveLine(int i) => $"{result.Measured} of {n} points" +
            (Remaining(i) is { } r ? $"\nabout {Duration(r)} left" : "");

        try
        {
            // The map shows from the start: the substrate's outline and the planned points, filled in as they come.
            map = MapBuilder.NewMap(recipe, null, names);
            map.FileName = label;
            map.PlannedX = points.Select(q => q.X).ToArray();
            map.PlannedY = points.Select(q => q.Y).ToArray();
            map.LiveStatus = LiveLine(0);
            map.ImagesFolder = result.ImagesFolder;   // each point's picture shows as it is measured
            _session.BeginLiveMap(map, label);
            result.Map = map;

            if (recipe.ZAlign == MapZAlign.OnceAtCenter)
            {
                Report(0, 0, 0, "Z align at the center");
                if (!await MoveAsync(ox, oy, result, "the center")) return result;
                var a = await AlignAsync(fromNominal: true, search: true);
                if (a == AlignOutcome.Cancelled) { result.Stopped = true; return result; }
                if (a == AlignOutcome.Failed) result.Skipped.Add("Center: Z align failed; the map used the height it reached");
            }

            for (int i = 0; i < n; i++)
            {
                if (ct.IsCancellationRequested) { result.Stopped = true; break; }
                var p = points[i];
                double sx = p.X + ox, sy = p.Y + oy;
                var pointWatch = Stopwatch.StartNew();

                if (!stage.Reaches(sx, sy))
                {
                    result.Skipped.Add($"{Pt(i)}: outside the stage's reach");
                    continue;
                }

                Report(i, p.X, p.Y, "Moving");
                _session.SetLiveMapProgress(map, i, LiveLine(i));
                var mv = await _api.StageMoveToAsync((float)sx, (float)sy, none);
                if (mv.Status == FsApiStatus.BadArgument)
                {
                    result.Skipped.Add($"{Pt(i)}: outside the stage's reach");
                    continue;
                }
                if (!mv.Ok)
                {
                    result.Error = $"The stage could not move to {Pt(i)} ({Describe(mv.Status)}).";
                    break;
                }
                double z = mv.Value?.Z ?? double.NaN;

                if (recipe.ZAlign == MapZAlign.EveryPoint)
                {
                    if (ct.IsCancellationRequested) { result.Stopped = true; break; }
                    Report(i, p.X, p.Y, "Z align");
                    // Only the run's first alignment searches the Z range when there is no signal: later, a point with
                    // none (off the sample, a hole) is skipped rather than searched.
                    var a = await AlignAsync(fromNominal: !aligned, search: !aligned);
                    if (a == AlignOutcome.Failed && aligned) a = await AlignAsync(fromNominal: true);
                    if (a == AlignOutcome.Cancelled) { result.Stopped = true; break; }
                    if (a == AlignOutcome.Failed)
                    {
                        result.Skipped.Add($"{Pt(i)}: Z align failed");
                        continue;
                    }
                    aligned = true;
                    z = _lastAlignZ;
                }

                if (ct.IsCancellationRequested) { result.Stopped = true; break; }
                // The camera's picture of the point, when the recipe saves images (the camera views show the live image
                // during the run, user 2026-11-22).
                if (result.ImagesFolder is { } dir && CameraService.Current.IsOpen)
                {
                    Report(i, p.X, p.Y, "Camera image");
                    await CameraService.Current.SnapshotAsync(Path.Combine(dir, $"P{i + 1:000} ({Mm(p.X)}, {Mm(p.Y)}).jpg"), ct: none);
                }

                Report(i, p.X, p.Y, "Measuring");
                if (simulate)
                    AppServices.Instrument.ConfigureSimulatedSingle(_session.BuildSimulatedSingleMeasurement(65.0, 0.0002, m2 => Bowl(m2, recipe, p)));
                if (!await _api.SingleMeasurementAsync(none))
                {
                    result.Error = $"The measurement at {Pt(i)} failed.";
                    break;
                }
                // The source waveplate's position unknown (its park failed): this point's data aren't valid, nor would any
                // later point's be.
                if (await MeasurementCoordinator.PlatePositionLostAsync(_api, none) is { } lost)
                {
                    result.Error = $"The measurement at {Pt(i)} failed: {lost}";
                    break;
                }
                var bytes = await _api.SaveSingleMeasurementExternalAsync(none);
                if (bytes is not { Length: > 0 })
                {
                    result.Error = $"The measurement at {Pt(i)} returned no data.";
                    break;
                }
                if (MeasurementCoordinator.IsStaleInstrumentMap(bytes))
                {
                    result.Error = MeasurementCoordinator.StaleInstrumentMapMessage;
                    break;
                }
                var sig = await _api.GetLastSignalsAsync(none);
                if (sig is not null && float.IsFinite(sig.ZHeight)) z = sig.ZHeight;

                var values = new List<double> { z };
                if (angleDetector)
                {
                    values.Add(sig?.FrontY ?? double.NaN);
                    values.Add(double.NaN);   // the corrected angle: this point's own, from its file (below)
                }
                var point = MapBuilder.PointFromSingle(Encoding.UTF8.GetString(bytes), p.X, p.Y, values.ToArray(),
                    sig is null ? null : (sig.AlignX, sig.AlignY, sig.AveInt), out var data);
                if (angleDetector && data.AnglesOfIncidence.Count > 0) point.ParamValues[^1] = data.AnglesOfIncidence[0];

                if (map.Points.Count == 0) MapBuilder.SetSpectralGrid(map, data);
                _session.AppendLiveMapPoint(map, point);
                result.Measured++;

                // Fit while the stage moves on; one fit at a time, in point order.
                await pendingFit;
                pendingFit = _session.FitLiveMapPointAsync(map, point);

                measuredSeconds += pointWatch.Elapsed.TotalSeconds;
                timed++;
            }

            await pendingFit;
        }
        catch (Exception ex)
        {
            AppLog.Error("Map run failed", ex);
            result.Error = ex.Message;
            try { await pendingFit; } catch { /* logged by the fit */ }
        }
        finally
        {
            // Where the instrument's scan leaves the stage, however the run ended (a stop, an error, an exception),
            // unless the connection is gone. Nothing here may throw: the result must reach the caller, so the
            // measured points go into the history.
            if (map is not null && _api.ConnectionState == FsConnectionState.Connected)
            {
                try
                {
                    if (recipe.ReturnToLoad)
                    {
                        Report(n, 0, 0, "Back to the load position");
                        await _api.StageHomeAsync(FsStageHome.Load, none);
                    }
                    else if (recipe.Offset == MapPatternOffset.CenterAtCurrentPosition)
                    {
                        await _api.StageMoveToAsync((float)ox, (float)oy, none);
                    }
                    else if (recipe.Offset == MapPatternOffset.FirstPointAtCurrentPosition && n > 0)
                    {
                        await _api.StageMoveToAsync((float)(ox + points[0].X), (float)(oy + points[0].Y), none);
                    }
                }
                catch (Exception ex) { AppLog.Error("Map run: the stage move at the end failed", ex); }
            }
            result.Elapsed = watch.Elapsed;
            await zone.EndAsync();
            if (map is not null)
            {
                try
                {
                    map.ZoneAveraged = zone.Single;
                    var sig = await SafeSignalsAsync();
                    map.Info = string.Format(CultureInfo.InvariantCulture,
                        "Model: {0}, Pattern: {1}, Date: {2:yyyy-MM-dd HH:mm}, Ver: FS Studio {3}{4}",
                        recipe.ModelName ?? (_session.Model?.Layers.Count > 0 ? "Current" : "None"),
                        recipe.Name, DateTime.Now, AppVersion(),
                        sig is not null && float.IsFinite(sig.Temperature) && sig.Temperature != 0 ? $", Temp: {sig.Temperature:0.0}" : "");
                    await _session.EndLiveMapAsync(map);
                }
                catch (Exception ex) { AppLog.Error("Map run: ending the live map failed", ex); }
            }
            if (timed >= 3) MapSettings.Current.SecondsPerPoint = measuredSeconds / timed;
        }
        return result;
    }

    private enum AlignOutcome { Aligned, Failed, Cancelled }

    private double _lastAlignZ = double.NaN;

    /// <param name="search">With no signal, the instrument searches for it down from the top of the Z range (9.04).</param>
    private async Task<AlignOutcome> AlignAsync(bool fromNominal, bool search = false)
    {
        var r = await _api.StageAutoAlignAsync(fromNominal, search, CancellationToken.None);
        if (!r.Ok || r.Value is null) return AlignOutcome.Failed;
        _lastAlignZ = r.Value.Stage?.Z ?? double.NaN;
        return r.Value.Result switch
        {
            0 => AlignOutcome.Aligned,
            2 => AlignOutcome.Cancelled,
            _ => AlignOutcome.Failed,
        };
    }

    private async Task<bool> MoveAsync(double x, double y, MapRunResult result, string where)
    {
        var mv = await _api.StageMoveToAsync((float)x, (float)y, CancellationToken.None);
        if (mv.Ok) return true;
        result.Error = $"The stage could not move to {where} ({Describe(mv.Status)}).";
        return false;
    }

    private async Task<FsSignals?> SafeSignalsAsync()
    {
        try { return await _api.GetLastSignalsAsync(CancellationToken.None); }
        catch { return null; }
    }

    private static string Describe(FsApiStatus s) => s switch
    {
        FsApiStatus.Busy => "the instrument is busy",
        FsApiStatus.BadArgument => "outside the stage's reach",
        FsApiStatus.NotSupported or FsApiStatus.NotAvailable => "no mapping stage",
        FsApiStatus.HardwareFault => "a motor fault",
        FsApiStatus.CommFailure => "the connection was lost",
        _ => s.ToString(),
    };

    /// <summary>Simulator: films 3 % thicker at the edge than the center, and 1 % thicker toward +X.</summary>
    private static void Bowl(Model.ModelObject model, MapRecipe recipe, MapPatternPoint p)
    {
        double r = 0.5 * Math.Max(recipe.SizeX, recipe.Substrate == MapSubstrate.Rectangle ? recipe.SizeY : 0);
        if (!(r > 0)) return;
        double u = Math.Sqrt(p.X * p.X + p.Y * p.Y) / r;
        double f = 1 + 0.03 * u * u + 0.01 * p.X / r;
        foreach (var layer in model.Layers)
            if (!layer.IsSubstrate && layer.Thickness is { Value: > 0 } t) t.Value *= f;
    }

    private static string Mm(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>
    /// Where the pattern's origin is on the stage. A pattern placed where the stage is goes on the center when the stage
    /// is at the load position (nothing is under the beam there): the first move takes the sample from load to the
    /// recipe's first point.
    /// </summary>
    public static (double X, double Y) Origin(MapRecipe recipe, IReadOnlyList<MapPatternPoint> points, FsStageState stage) =>
        stage.AtLoad
            ? ScanPatternGenerator.Origin(recipe, points, 0, 0)
            : ScanPatternGenerator.Origin(recipe, points, stage.X, stage.Y);

    /// <summary>"40 s", "12 min", "1.5 h".</summary>
    public static string Duration(TimeSpan t) =>
        t.TotalSeconds < 90 ? $"{t.TotalSeconds:0} s" : t.TotalMinutes < 90 ? $"{t.TotalMinutes:0} min" : $"{t.TotalHours:0.#} h";

    private static string AppVersion()
    {
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            return typeof(MapScanRunner).Assembly.GetName().Version?.ToString(3) ?? "";
        }
    }
}
