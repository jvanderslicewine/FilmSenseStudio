using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>Which results the Data Export window lists: a re-analysis with the Analysis window's model or with a model
/// file, or what the map files store.</summary>
public enum ExportModelChoice { Current, File, Saved }

/// <summary>
/// The Data Export window's contents. Like Plot Studio's, they live OUTSIDE the page, so the datasets, the results, the
/// selected points and a running analysis survive clicking around the app (not a restart). The page shows this state
/// and redraws on <see cref="Changed"/>. Everything here runs on the UI thread; only the fits run elsewhere.
/// </summary>
public static class DataExportState
{
    public static readonly DataExportSet Set = new();

    public static ExportModelChoice ModelChoice = ExportModelChoice.Current;

    /// <summary>The opened model file's model (never changed: every fit works on a copy), and its name.</summary>
    public static ModelObject? FileModel;
    public static string? FileModelName;

    /// <summary>Maps: the points compared, as indices in the first map (the one shown).</summary>
    public static readonly SortedSet<int> SelectedPoints = new();

    /// <summary>The result shown: a map's colors, the map table and the plot's Y axis (a result key).</summary>
    public static string? Parameter;

    /// <summary>The plot's X axis (a <see cref="DataExportSet.XChoices"/> key).</summary>
    public static string XAxis = DataExportSet.XName;

    /// <summary>Maps: the plot shows the average of the selected points, one marker per map, in place of every point
    /// (where the X axis allows it: <see cref="DataExportSet.CanAverage"/>).</summary>
    public static bool PlotAverage;

    /// <summary>Maps: the dataset whose values color the map (null = the first one listed).</summary>
    public static ExportDataset? Shown;

    /// <summary>What the results in the table came from ("Current model, 14:32"); empty before an analysis.</summary>
    public static string ResultsNote = string.Empty;

    /// <summary>The last message: files that could not be added, how an analysis ended.</summary>
    public static string Status = string.Empty;
    public static bool StatusIsError;

    public static bool IsRunning { get; private set; }

    /// <summary>A running analysis: how far it is (0 to 1) and what it is doing.</summary>
    public static double Progress { get; private set; }
    public static string ProgressText { get; private set; } = string.Empty;

    /// <summary>Something changed; true when it is only the progress of a running analysis.</summary>
    public static event Action<bool>? Changed;

    private static CancellationTokenSource? _cancel;

    private static void Raise(bool progressOnly = false) => Changed?.Invoke(progressOnly);

    private static void Say(string text, bool error = false)
    {
        Status = text ?? string.Empty;
        StatusIsError = error;
    }

    // ---- Datasets ---------------------------------------------------------------------------------------------

    /// <summary>Adds data files (read off the UI thread). Files that can't be used are named in <see cref="Status"/>.</summary>
    public static Task AddFilesAsync(IEnumerable<string> paths) =>
        AddAsync(paths.Select(p => (System.IO.Path.GetFileName(p), (Func<ExportDataset>)(() => DataExportSet.Open(p)))).ToList());

    /// <summary>Adds measurements from the history.</summary>
    public static Task AddHistoryAsync(IEnumerable<MeasurementLogEntry> entries) =>
        AddAsync(entries.Select(e =>
        {
            string name = e.Name ?? $"{e.Kind} {e.Time:yyyy-MM-dd HH:mm:ss}";
            return (name, (Func<ExportDataset>)(() =>
                DataExportSet.Open(MeasurementLog.ReadData(e) ?? Array.Empty<byte>(), name, $"Measurement history, {e.Time:yyyy-MM-dd HH:mm:ss}")));
        }).ToList());

    private static async Task AddAsync(List<(string Label, Func<ExportDataset> Open)> items)
    {
        if (IsRunning || items.Count == 0) return;
        var refused = new List<string>();
        int added = 0;
        foreach (var (label, open) in items)
        {
            try
            {
                var d = await Task.Run(open);
                if (IsRunning) break;   // an analysis was started meanwhile: its datasets are settled
                if (Set.TryAdd(d) is { } why)
                {
                    refused.Add($"{label}: {why}.");
                    continue;
                }

                added++;
                // The first map: every point is selected, so the table opens with the whole map's statistics.
                if (Set.Datasets.Count == 1 && d.Map != null)
                {
                    SelectedPoints.Clear();
                    for (int i = 0; i < d.Map.Points.Count; i++) SelectedPoints.Add(i);
                }
            }
            catch (Exception ex)
            {
                refused.Add($"{label}: {ex.Message.TrimEnd('.')}.");
            }
        }

        if (ModelChoice == ExportModelChoice.Saved && !Set.IsMaps) ModelChoice = ExportModelChoice.Current;
        if (refused.Count == 0) Say(added == 1 ? "1 dataset added." : $"{added} datasets added.");
        else Say((added > 0 ? $"{added} added. " : string.Empty) + "Not added:\n" + string.Join("\n", refused), error: true);
        Raise();
    }

    public static void Remove(ExportDataset d)
    {
        if (IsRunning) return;
        var renumber = Set.Remove(d);
        if (renumber != null)
        {
            // Another map leads now: the selected points keep their places under its numbering.
            var moved = SelectedPoints.Where(i => i >= 0 && i < renumber.Length).Select(i => renumber[i]).ToList();
            SelectedPoints.Clear();
            foreach (int i in moved) SelectedPoints.Add(i);
        }

        if (ReferenceEquals(Shown, d)) Shown = null;
        if (Set.Datasets.Count == 0) Clear();
        else Raise();
    }

    public static void Clear()
    {
        if (IsRunning) return;
        Set.Datasets.Clear();
        Set.ClearResults();
        SelectedPoints.Clear();
        Shown = null;
        Parameter = null;
        XAxis = DataExportSet.XName;
        PlotAverage = false;
        ResultsNote = string.Empty;
        if (ModelChoice == ExportModelChoice.Saved) ModelChoice = ExportModelChoice.Current;
        Say(string.Empty);
        Raise();
    }

    public static void SetIncluded(ExportDataset d, bool included)
    {
        if (d.Included == included) return;
        d.Included = included;
        Raise();
    }

    /// <summary>Makes <see cref="Parameter"/> and <see cref="XAxis"/> choices that exist among the results.</summary>
    public static void SettleChoices()
    {
        var keys = Set.ResultKeys();
        if (Parameter == null || !keys.Contains(Parameter)) Parameter = keys.FirstOrDefault();
        if (!Set.XChoices().Any(c => c.Key == XAxis)) XAxis = DataExportSet.XName;
        if (Shown != null && (!Set.Datasets.Contains(Shown) || !Shown.Included)) Shown = null;
    }

    /// <summary>Maps: the dataset whose values color the map (the chosen one, else the first included).</summary>
    public static ExportDataset? ShownMap =>
        Shown is { Included: true } && Set.Datasets.Contains(Shown) ? Shown : Set.Datasets.FirstOrDefault(d => d.Included && d.Map != null);

    // ---- Analysis ---------------------------------------------------------------------------------------------

    public static void Cancel() => _cancel?.Cancel();

    /// <summary>
    /// Re-analyzes the ticked datasets with the chosen model (or takes the maps' stored results) and replaces every
    /// dataset's results, so a table never mixes two analyses. Each Single Point measurement is fitted as the Fit
    /// button fits it, each map as the Analysis window's map fit fits it.
    /// </summary>
    public static async Task AnalyzeAsync()
    {
        if (IsRunning) return;
        var included = Set.Datasets.Where(d => d.Included).ToList();
        if (included.Count == 0)
        {
            Say(Set.Datasets.Count == 0 ? "Add data first." : "Tick at least one dataset.", error: true);
            Raise();
            return;
        }

        AnalysisSession.BatchSetup? setup = null;
        string with;
        switch (ModelChoice)
        {
            case ExportModelChoice.Saved:
                if (!Set.IsMaps)
                {
                    Say("Only map files store results. Choose a model.", error: true);
                    Raise();
                    return;
                }
                with = "As saved in the files";
                break;
            case ExportModelChoice.File:
                if (FileModel == null)
                {
                    Say("Open a model file first.", error: true);
                    Raise();
                    return;
                }
                setup = new AnalysisSession.BatchSetup(FileModel, new DisplayedRange(), LedFromData: true);
                with = $"Model file {FileModelName}";
                break;
            default:
                setup = AppServices.Analysis.CurrentBatchSetup(out string why);
                if (setup == null)
                {
                    Say(why, error: true);
                    Raise();
                    return;
                }
                with = "Current model" + WindowText(setup.Range);
                break;
        }

        var dispatcher = DispatcherQueue.GetForCurrentThread();
        using var cts = new CancellationTokenSource();
        _cancel = cts;
        var ct = cts.Token;
        Set.ClearResults();
        ResultsNote = string.Empty;
        IsRunning = true;
        Progress = 0;
        ProgressText = "Analyzing…";
        Say(string.Empty);
        Raise();

        void Report(double fraction, string text) => dispatcher?.TryEnqueue(() =>
        {
            if (!IsRunning) return;
            Progress = Math.Clamp(fraction, 0, 1);
            ProgressText = text;
            Raise(progressOnly: true);
        });

        string? failure = null;
        try
        {
            if (setup == null)
            {
                foreach (var d in included) d.SetSavedResults();
                Set.ResultsAreSaved = true;
            }
            else if (!Set.IsMaps)
            {
                var data = included.Select(d => d.Point!).ToList();
                var results = await Task.Run(() => AnalysisSession.FitDataCopies(data, setup,
                    (done, n) => Report((double)done / n, $"Analyzing {done} of {n}"), ct));
                for (int i = 0; i < included.Count; i++) included[i].SetResult(results[i]);
                Set.ResultModel = setup.Model;
            }
            else
            {
                for (int m = 0; m < included.Count && !ct.IsCancellationRequested; m++)
                {
                    var d = included[m];
                    int index = m;
                    var result = await Task.Run(() => AnalysisSession.FitMapCopy(d.Map!, setup,
                        (done, n) => Report((index + (double)done / n) / included.Count, $"{d.Name}: point {done} of {n}"), ct));
                    d.SetResult(result);
                }

                Set.ResultModel = setup.Model;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Data Export analysis failed", ex);
            failure = ex.Message;
        }
        finally
        {
            IsRunning = false;
            _cancel = null;
        }

        int got = included.Count(d => d.HasResults);
        int errors = included.Count(d => d.Error != null);
        ResultsNote = got > 0 ? $"{with}, {DateTime.Now:HH:mm}" : string.Empty;
        if (failure != null) Say($"The analysis failed: {failure}", error: true);
        else if (ct.IsCancellationRequested) Say($"Cancelled: {got} of {included.Count} analyzed.", error: true);
        else if (errors > 0) Say($"{got} of {included.Count} analyzed. {errors} could not be {(setup == null ? "read" : "fitted")} (marked in the list).", error: true);
        else Say(included.Count == 1 ? "1 dataset analyzed." : $"{included.Count} datasets analyzed.");
        SettleChoices();
        Raise();
    }

    /// <summary>", 400–950 nm" and the LEDs left out, for a fit window that is set; else "".</summary>
    public static string WindowText(DisplayedRange? range)
    {
        if (range == null || !(range.MaxWavelength > range.MinWavelength && range.MinWavelength > 0)) return string.Empty;
        int outs = range.ExcludedWavelengths?.Count ?? 0;
        return $", {range.MinWavelength:0.#}–{range.MaxWavelength:0.#} nm" + (outs == 0 ? string.Empty : outs == 1 ? ", 1 wavelength left out" : $", {outs} wavelengths left out");
    }
}
