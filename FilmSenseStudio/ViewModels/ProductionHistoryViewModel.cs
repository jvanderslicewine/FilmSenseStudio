#nullable enable
using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Data;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Factory Setup ▸ Production History: every calibration value reported for each system (the spectrometer
/// lineshapes, the Wavelength Calibration procedure's steps, System Calibrations), with the production check
/// and the alarm settings (σ tolerances and the procedure's fixed Fit Diff limits — session edits until Save).
/// The view renders the tables; this keeps the records and the settings. Attach/Detach follow the view's
/// Loaded/Unloaded (the view and this are rebuilt on every navigation).
/// </summary>
public sealed partial class ProductionHistoryViewModel : ObservableObject
{
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    /// <summary>The history, newest first (re-read on every change).</summary>
    public List<ProductionRecord> Records { get; private set; } = new();

    /// <summary>Raised after <see cref="Records"/> or the alarm settings changed (the view re-renders).</summary>
    public event Action? Changed;

    [ObservableProperty] private string _statusText = "";

    public void Attach()
    {
        ProductionHistory.Changed += OnChanged;
        ProductionAlarms.Changed += OnChanged;
        WvlCalArchive.Changed += OnChanged;
        Refresh();
    }

    public void Detach()
    {
        ProductionHistory.Changed -= OnChanged;
        ProductionAlarms.Changed -= OnChanged;
        WvlCalArchive.Changed -= OnChanged;
    }

    private void OnChanged() => _dispatcher.TryEnqueue(Refresh);

    public void Refresh()
    {
        try { Records = ProductionHistory.Records; }
        catch (Exception ex)
        {
            AppLog.Error("Production history: reading failed", ex);
            Records = new();
        }
        OnPropertyChanged(nameof(ArchiveRoot));
        RaiseAlarmProperties();
        Changed?.Invoke();
    }

    /// <summary>The Wavelength Cal folder (run files + ProductionHistory.json); changing it switches history.</summary>
    public string ArchiveRoot
    {
        get => WvlCalArchive.ArchiveRoot;
        set => WvlCalArchive.ArchiveRoot = value;
    }

    // ---- record maintenance (failures go to the status line) ----

    public void SetIncludeInReference(ProductionRecord rec, bool include) =>
        Change(() => ProductionHistory.SetIncludeInReference(rec.Id, include), "changing the reference flag");

    public void Delete(ProductionRecord rec) => Change(() => ProductionHistory.Delete(rec.Id), "deleting the record");

    public int ClearAll()
    {
        int n = 0;
        if (Change(() => n = ProductionHistory.ClearAll(), "clearing the history"))
            StatusText = $"Production history cleared ({n} record(s)).";
        return n;
    }

    private bool Change(Action change, string what)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"Production history: {what} failed", ex);
            StatusText = $"Production history: {what} FAILED — {ex.Message}";
            return false;
        }
        finally { Refresh(); }
    }

    // ---- alarm settings ----

    /// <summary>Production check: Fit Diffs flagged above the average + this many σ.</summary>
    public double FitDiffToleranceSigma
    {
        get => ProductionAlarms.FitDiffSigma;
        set { if (value > 0) ProductionAlarms.FitDiffSigma = value; }
    }

    /// <summary>Production check: every other value flagged beyond the average ± this many σ.</summary>
    public double ParamToleranceSigma
    {
        get => ProductionAlarms.ParamSigma;
        set { if (value > 0) ProductionAlarms.ParamSigma = value; }
    }

    // The procedure's fixed Fit Diff limits, shown ×1000 (the Fit Diff scale everywhere in the app).
    public double StraightThroughLimit { get => LimitX1000(CalStageKind.StraightThrough); set => SetLimitX1000(CalStageKind.StraightThrough, value); }
    public double SystemCalLimit { get => LimitX1000(CalStageKind.SystemCal); set => SetLimitX1000(CalStageKind.SystemCal, value); }
    public double WvlFitLimit { get => LimitX1000(CalStageKind.WvlModelFit); set => SetLimitX1000(CalStageKind.WvlModelFit, value); }
    public double FinalCalLimit { get => LimitX1000(CalStageKind.FinalSystemCal); set => SetLimitX1000(CalStageKind.FinalSystemCal, value); }

    private static double LimitX1000(string kind) => (ProductionAlarms.Limit(kind) ?? double.NaN) * 1000.0;

    private static void SetLimitX1000(string kind, double x1000)
    {
        if (x1000 > 0 && double.IsFinite(x1000)) ProductionAlarms.SetLimit(kind, Math.Round(x1000, 6) / 1000.0);
    }

    public bool AlarmsUnsaved => ProductionAlarms.Unsaved;

    /// <summary>Next to Save: "Not saved" (caution color) while an edit is unsaved, else "Saved".</summary>
    public string AlarmStatusText => AlarmsUnsaved ? "Not saved" : "Saved";

    public string AlarmStatusTip => AlarmsUnsaved
        ? $"These settings apply until the software is restarted, then return to the saved defaults ({ProductionAlarms.SavedText}). Save to keep them."
        : $"Saved defaults: {ProductionAlarms.SavedText}";

    [RelayCommand(CanExecute = nameof(AlarmsUnsaved))]
    private void SaveAlarms() => ProductionAlarms.Save();

    private void RaiseAlarmProperties()
    {
        OnPropertyChanged(nameof(FitDiffToleranceSigma));
        OnPropertyChanged(nameof(ParamToleranceSigma));
        OnPropertyChanged(nameof(StraightThroughLimit));
        OnPropertyChanged(nameof(SystemCalLimit));
        OnPropertyChanged(nameof(WvlFitLimit));
        OnPropertyChanged(nameof(FinalCalLimit));
        OnPropertyChanged(nameof(AlarmsUnsaved));
        OnPropertyChanged(nameof(AlarmStatusText));
        OnPropertyChanged(nameof(AlarmStatusTip));
        SaveAlarmsCommand.NotifyCanExecuteChanged();
    }
}
