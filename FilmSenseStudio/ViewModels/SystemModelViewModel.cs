#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;
using FilmSenseStudio.SystemModel;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// The System chip's editor in the Analysis panel (System Model mode): the LEDs in the fit, the system parameters
/// grouped as on the instrument (each per LED, the same for all LEDs, or λ-dependent), the fits (joint, FS-1's
/// sequence, every record) and the comparison with FS-1's own results for the selected record.
/// RMSE is shown ×1000, as everywhere in FS Studio.
/// </summary>
public sealed partial class SystemModelViewModel : ObservableObject
{
    private readonly AnalysisSession _session = AppServices.Analysis;
    private readonly DispatcherQueue _dispatcher;
    private SystemModelState? _state;   // the state the rows were built for
    private CancellationTokenSource? _cts;

    // Group expanders keep their state across rebuilds and navigation (collapsed by default).
    private static readonly Dictionary<string, bool> ExpandedGroups = new();

    public ObservableCollection<SystemParamGroupViewModel> Groups { get; } = new();
    public ObservableCollection<SystemLedViewModel> Leds { get; } = new();
    public ObservableCollection<SystemCompareRowViewModel> Comparison { get; } = new();

    /// <summary>What the FS-1 comparison table shows: RMSE or one of FS-1's logged parameters.</summary>
    private static readonly (string Name, Func<Fs1OpticsResult, double> Fs1, Func<SystemParameters, SpectralParameter>? Studio)[] Quantities =
    {
        ("RMSE", f => f.OpticsFitDiff * 1000, null),
        ("Detector rotation", f => f.RotDet, p => p.RotDet),
        ("Compensator retardance", f => f.RetComp, p => p.RetComp),
        ("Compensator azimuth", f => f.RotComp, p => p.RotComp),
        ("BS2 azimuth", f => f.RotP2, p => p.BsRotation[1]),
        ("BS3 azimuth", f => f.RotP3, p => p.BsRotation[2]),
        ("BS1 angle of incidence", f => f.BsAoi[0], p => p.BsAoi[0]),
        ("BS2 angle of incidence", f => f.BsAoi[1], p => p.BsAoi[1]),
        ("BS3 angle of incidence", f => f.BsAoi[2], p => p.BsAoi[2]),
        ("BS4 angle of incidence", f => f.BsAoi[3], p => p.BsAoi[3]),
        ("Detector 2 gain", f => f.Gains[0], p => p.Gains[1]),
        ("Detector 3 gain", f => f.Gains[1], p => p.Gains[2]),
        ("Detector 4 gain", f => f.Gains[2], p => p.Gains[3]),
        ("Lens retardance (0/90)", f => f.Cw, p => p.Cw),
        ("Lens retardance (±45)", f => f.Sw, p => p.Sw),
    };

    public IReadOnlyList<string> ComparisonQuantities { get; } = Quantities.Select(q => q.Name).ToList();

    private static bool s_compareExpanded;

    /// <summary>The FS-1 comparison section's expander (collapsed by default; remembered).</summary>
    public bool CompareExpanded
    {
        get => s_compareExpanded;
        set => SetProperty(ref s_compareExpanded, value);
    }

    [ObservableProperty]
    private int _comparisonIndex;

    partial void OnComparisonIndexChanged(int value) => RefreshComparison();

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    public bool IsIdle => !IsBusy;

    partial void OnIsBusyChanged(bool value) => RefreshEditors();

    /// <summary>The setup (parameter modes, included LEDs, Reset) can change: no fit runs, this editor's or the toolbar's,
    /// nor another operation (a fit works on the setup as it started).</summary>
    public bool CanEditSetup => !IsBusy && !_session.IsBusy;

    private void RefreshEditors()
    {
        OnPropertyChanged(nameof(CanEditSetup));
        ResetParametersCommand.NotifyCanExecuteChanged();
        foreach (var g in Groups)
            foreach (var r in g.Rows) r.RefreshCanEdit();
        foreach (var led in Leds) led.RefreshCanEdit();
    }

    [ObservableProperty]
    private bool _isBatchRunning;

    [ObservableProperty]
    private double _batchDone;

    [ObservableProperty]
    private double _batchTotal = 1;

    /// <summary>The System chip is selected: show this editor instead of the layer editor.</summary>
    public bool IsActive => _session.IsSystemMode && _session.SystemActiveChip < 0;

    public string DataInfo
    {
        get
        {
            var s = _session.CurrentSystemModel;
            if (s == null) return string.Empty;
            var d = s.Data;
            if (d.IsSimulation)
                return $"Simulation · {d.LedCount} LEDs · wavelengths from {System.IO.Path.GetFileName(d.WavelengthSource)} · the system matrix and its inverse are on the Graphs Matrix tab";
            string records = d.Records.Count == 1 ? "1 record" : $"{d.Records.Count} records";
            string skipped = d.SkippedRecords > 0 ? $" ({d.SkippedRecords} cancelled skipped)" : string.Empty;
            return $"{records}{skipped} · {d.LedCount} LEDs · wavelengths from {System.IO.Path.GetFileName(d.WavelengthSource)}";
        }
    }

    public string FitDiffText => double.IsFinite(_session.SystemFitDiff)
        ? $"RMSE {(_session.SystemFitDiff * 1000).ToString("0.###", CultureInfo.InvariantCulture)}"
        : "RMSE -";

    public bool HasBatch => _session.CurrentSystemModel?.LastBatch != null;

    /// <summary>Calibration data is open (not a simulation): fits, RMSE and the FS-1 comparison apply.</summary>
    public bool HasMeasurement => _session.CurrentSystemModel?.Data.IsSimulation == false;

    public SystemModelViewModel()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _session.SystemModelChanged += (_, _) => RunOnUi(SyncFromSession);
        _session.GeneratedChanged += (_, _) => RunOnUi(RefreshResults);
        _session.SystemBatchChanged += (_, _) => RunOnUi(() => OnPropertyChanged(nameof(HasBatch)));
        _session.BusyChanged += (_, _) => RunOnUi(RefreshEditors);   // a fit started or ended (here or on the toolbar)
        SyncFromSession();
    }

    private void SyncFromSession()
    {
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(DataInfo));
        OnPropertyChanged(nameof(HasBatch));
        OnPropertyChanged(nameof(HasMeasurement));
        var s = _session.CurrentSystemModel;
        if (!ReferenceEquals(s, _state))
        {
            Rebuild(s);
            return;
        }
        foreach (var g in Groups)
            foreach (var r in g.Rows) r.Refresh();
        RefreshResults();
    }

    private void Rebuild(SystemModelState? s)
    {
        foreach (var g in Groups)
            foreach (var r in g.Rows) r.Detach();
        Groups.Clear();
        Leds.Clear();
        _state = s;
        if (s != null)
        {
            foreach (var grp in s.Parameters.Grouped().GroupBy(g => g.Group))
            {
                var vm = new SystemParamGroupViewModel(grp.Key, ExpandedGroups.TryGetValue(grp.Key, out bool open) && open,
                    expanded => ExpandedGroups[grp.Key] = expanded);
                foreach (var (_, p) in grp) vm.Rows.Add(new SystemParamRowViewModel(p, s, this));
                Groups.Add(vm);
            }
            for (int i = 0; i < s.LedCount; i++) Leds.Add(new SystemLedViewModel(s, i, this));
        }
        RefreshResults();
    }

    private void RefreshResults()
    {
        OnPropertyChanged(nameof(FitDiffText));
        var fd = _session.SystemLedFitDiff;
        foreach (var led in Leds) led.SetFitDiff(led.Index < fd.Length ? fd[led.Index] : double.NaN);
        RefreshComparison();
    }

    private void RefreshComparison()
    {
        Comparison.Clear();
        var s = _session.CurrentSystemModel;
        if (s == null) return;
        var q = Quantities[Math.Clamp(ComparisonIndex, 0, Quantities.Length - 1)];
        var rec = s.Record;
        var wl = s.Data.Wavelengths;
        for (int i = 0; i < s.LedCount; i++)
        {
            double fs1 = i < rec.Fs1.Length && rec.Fs1[i] is { } f ? q.Fs1(f) : double.NaN;
            double studio = q.Studio == null
                ? (i < _session.SystemLedFitDiff.Length ? _session.SystemLedFitDiff[i] * 1000 : double.NaN)
                : q.Studio(s.Parameters).Value(i, wl[i]);
            Comparison.Add(new SystemCompareRowViewModel($"{wl[i]:0} nm", Fmt(fs1), Fmt(studio), Fmt(studio - fs1)));
        }

        static string Fmt(double v) => double.IsFinite(v) ? v.ToString("0.0000", CultureInfo.InvariantCulture) : "-";
    }

    // ---- Fits ---------------------------------------------------------------------------------------

    [RelayCommand]
    private Task FitAsync() => RunFitAsync(fs1Sequence: false);

    /// <summary>FS-1's own per-LED procedure from its starting values (sets every parameter per LED).</summary>
    [RelayCommand]
    private Task ReplicateFs1Async() => RunFitAsync(fs1Sequence: true);

    private async Task RunFitAsync(bool fs1Sequence)
    {
        if (IsBusy || !_session.IsSystemMode) return;
        IsBusy = true;
        Status = fs1Sequence ? "Replicating the FS-1 fit..." : "Fitting...";
        _cts = new CancellationTokenSource();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var outcome = await _session.FitSystemAsync(fs1Sequence, _cts.Token);
            var r = _session.CurrentSystemModel?.LastFit;
            Status = r == null ? "Fit failed."
                : !string.IsNullOrEmpty(r.Error) ? $"Fit failed: {r.Error}"
                : r.Cancelled ? "Fit cancelled."
                : $"{r.Method}: RMSE {outcome.Mse.ToString("0.###", CultureInfo.InvariantCulture)} ({watch.Elapsed.TotalSeconds:0.0} s).";
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }

    /// <summary>Fits every record: "fs1" = FS-1's sequence, anything else = the joint fit with the current setup.</summary>
    [RelayCommand]
    private async Task FitAllRecordsAsync(string? kind)
    {
        var s = _session.CurrentSystemModel;
        if (IsBusy || s == null) return;
        bool fs1 = kind == "fs1";
        int total = s.Data.Records.Count;
        IsBusy = true;
        IsBatchRunning = true;
        BatchTotal = total;
        BatchDone = 0;
        Status = $"Fitting {total} records...";
        _cts = new CancellationTokenSource();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var progress = new Progress<int>(n =>
        {
            BatchDone = n;
            Status = $"Fitting record {n} of {total}...";
        });
        try
        {
            var b = await _session.FitAllSystemRecordsAsync(fs1, progress, _cts.Token);
            Status = b == null ? "A fit is already running."
                : b.Completed < total ? $"Stopped after {b.Completed} of {total} records."
                : $"Fitted all {total} records ({b.Method}, {watch.Elapsed.TotalSeconds:0} s). The Dynamic tab plots the values vs time.";
        }
        catch (Exception ex)
        {
            Status = $"Fit all records failed: {ex.Message}";
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsBatchRunning = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    /// <summary>Every system parameter back to FS-1's starting value and fit flag, per LED.</summary>
    [RelayCommand(CanExecute = nameof(CanEditSetup))]
    private void ResetParameters()
    {
        if (!CanEditSetup) return;
        _session.ResetSystemParameters();
        Status = "System parameters reset to FS-1's starting values.";
    }

    /// <summary>An editor's change while a fit runs is refused: <paramref name="revert"/> puts its control back to the
    /// value the setup keeps (once the control's own change has finished), and the status line says why.</summary>
    internal bool RefusedWhileBusy(Action revert)
    {
        if (CanEditSetup) return false;
        Status = AnalysisSession.BusyMessage;
        _dispatcher?.TryEnqueue(() => revert());
        return true;
    }

    /// <summary>The Fit-all-records result as CSV: time, temperatures, RMSE (×1000) and every fitted value per
    /// record, then FS-1's logged values under the same names.</summary>
    public string BuildBatchCsv()
    {
        var s = _session.CurrentSystemModel;
        var b = s?.LastBatch;
        if (s == null || b == null) return string.Empty;
        var wl = s.Data.Wavelengths;
        string Name(string key)
        {
            int led = SystemKeys.Led(key);
            string label = SystemKeys.Label(s.Parameters, SystemKeys.Base(key));
            return led >= 0 && led < wl.Length ? $"{label} {wl[led]:0} nm" : label;
        }
        bool IsFitDiff(string key) => SystemKeys.Base(key) == "FitDiff";

        var keys = b.Series.Keys.ToList();
        var fs1Keys = b.Fs1Series.Keys.ToList();
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        var header = new List<string> { "Record", "Time [h]", "Temp", "SrcTemp", "RMSE (x1000)" };
        header.AddRange(keys.Select(k => IsFitDiff(k) ? $"{Name(k)} (x1000)" : Name(k)));
        header.AddRange(fs1Keys.Select(k => IsFitDiff(k) ? $"FS-1 {Name(k)} (x1000)" : $"FS-1 {Name(k)}"));
        sb.AppendLine(string.Join(",", header.Select(Quote)));
        for (int r = 0; r < b.Completed; r++)
        {
            var row = new List<string>
            {
                (r + 1).ToString(ci),
                b.TimeHours[r].ToString("R", ci),
                b.Temperature[r].ToString("R", ci),
                b.SourceTemperature[r].ToString("R", ci),
                (b.FitDiff[r] * 1000).ToString("R", ci),
            };
            row.AddRange(keys.Select(k => (b.Series[k][r] * (IsFitDiff(k) ? 1000 : 1)).ToString("R", ci)));
            row.AddRange(fs1Keys.Select(k => (b.Fs1Series[k][r] * (IsFitDiff(k) ? 1000 : 1)).ToString("R", ci)));
            sb.AppendLine(string.Join(",", row));
        }
        return sb.ToString();

        static string Quote(string s) => s.Contains(',') ? $"\"{s}\"" : s;
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }
}

/// <summary>A collapsible group of system parameters ("Compensator", "Beam splitter 1", ...).</summary>
public sealed partial class SystemParamGroupViewModel : ObservableObject
{
    private readonly Action<bool> _expandedChanged;

    public SystemParamGroupViewModel(string name, bool expanded, Action<bool> expandedChanged)
    {
        Name = name;
        _isExpanded = expanded;
        _expandedChanged = expandedChanged;
    }

    public string Name { get; }
    public ObservableCollection<SystemParamRowViewModel> Rows { get; } = new();

    [ObservableProperty]
    private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value) => _expandedChanged(value);
}

/// <summary>One system parameter: its wavelength dependence and the values that mode uses.</summary>
public sealed partial class SystemParamRowViewModel : ObservableObject
{
    private readonly SystemModelState _state;
    private readonly SystemModelViewModel _owner;
    private SpectralMode _builtMode;
    private int _builtOrder = -1;

    public SystemParamRowViewModel(SpectralParameter p, SystemModelState state, SystemModelViewModel owner)
    {
        P = p;
        _state = state;
        _owner = owner;
        BuildValues();
    }

    /// <summary>The mode and order can change now (<see cref="SystemModelViewModel.CanEditSetup"/>).</summary>
    public bool CanEdit => _owner.CanEditSetup;

    public void RefreshCanEdit() => OnPropertyChanged(nameof(CanEdit));

    public SpectralParameter P { get; }
    public string Label => string.IsNullOrEmpty(P.Unit) || P.Unit == "deg" ? P.Label : $"{P.Label} ({P.Unit})";
    public ObservableCollection<SystemValueViewModel> Values { get; } = new();

    private static readonly string[] Modes = { "Per LED", "Same for all LEDs", "λ-dependent" };
    private static readonly string[] Orders = { "Constant", "Linear in 500/λ", "Quadratic in 500/λ" };

    public IReadOnlyList<string> ModeOptions => Modes;
    public IReadOnlyList<string> OrderOptions => Orders;

    public int ModeIndex
    {
        get => (int)P.Mode;
        set
        {
            if (value < 0 || value == (int)P.Mode || _owner.RefusedWhileBusy(() => OnPropertyChanged(nameof(ModeIndex)))) return;
            AppServices.Analysis.SetSystemParameterMode(P, (SpectralMode)value);
        }
    }

    public int OrderIndex
    {
        get => P.Order;
        set
        {
            if (value < 0 || value == P.Order || _owner.RefusedWhileBusy(() => OnPropertyChanged(nameof(OrderIndex)))) return;
            AppServices.Analysis.SetSystemParameterMode(P, SpectralMode.Parameterized, value);
        }
    }

    public bool IsSeries => P.Mode == SpectralMode.Parameterized;

    /// <summary>Re-syncs after the session changed the mode, order or fit flags.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(ModeIndex));
        OnPropertyChanged(nameof(OrderIndex));
        OnPropertyChanged(nameof(IsSeries));
        if (P.Mode != _builtMode || (P.Mode == SpectralMode.Parameterized && P.Order != _builtOrder)) BuildValues();
    }

    public void Detach()
    {
        foreach (var v in Values) v.Detach();
    }

    private void BuildValues()
    {
        Detach();
        Values.Clear();
        _builtMode = P.Mode;
        _builtOrder = P.Order;
        double step = P.Unit == "deg" ? 0.01 : 0.001;
        switch (P.Mode)
        {
            case SpectralMode.PerLed:
                for (int i = 0; i < P.PerLed.Count && i < _state.LedCount; i++)
                    Values.Add(new SystemValueViewModel(P.PerLed[i], $"{_state.Data.Wavelengths[i]:0} nm", step));
                break;
            case SpectralMode.Shared:
                Values.Add(new SystemValueViewModel(P.Shared, "All LEDs", step));
                break;
            default:
                string[] names = { "c0", "c1 · (500/λ)", "c2 · (500/λ)²" };
                for (int k = 0; k <= Math.Min(P.Order, P.Coeffs.Count - 1); k++)
                    Values.Add(new SystemValueViewModel(P.Coeffs[k], names[k], step));
                break;
        }
    }
}

/// <summary>One editable value (a per-LED value, the shared value or a series coefficient) with its Fit flag.</summary>
public sealed class SystemValueViewModel : INotifyPropertyChanged
{
    public SystemValueViewModel(Parameter p, string name, double smallStep)
    {
        Param = p;
        Name = name;
        SmallStep = smallStep;
        p.PropertyChanged += OnParamChanged;
    }

    public Parameter Param { get; }
    public string Name { get; }
    public double SmallStep { get; }

    public double Value
    {
        get => Param.Value;
        set
        {
            if (double.IsNaN(value) || value == Param.Value) return;
            Param.Value = value;
            _ = AppServices.Analysis.GenerateAsync();
        }
    }

    public bool Fit
    {
        get => Param.Fit;
        set => Param.Fit = value;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Re-reads the value after the bounds dialog.</summary>
    public void ApplyEdited()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Fit)));
        _ = AppServices.Analysis.GenerateAsync();
    }

    public void Detach() => Param.PropertyChanged -= OnParamChanged;

    private void OnParamChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Parameter.Value) or nameof(Parameter.Fit))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(e.PropertyName));
    }
}

/// <summary>An LED: whether it takes part in fits, and its current RMSE (×1000).</summary>
public sealed partial class SystemLedViewModel : ObservableObject
{
    private readonly SystemModelState _state;
    private readonly SystemModelViewModel _owner;

    public SystemLedViewModel(SystemModelState state, int index, SystemModelViewModel owner)
    {
        _state = state;
        _owner = owner;
        Index = index;
        Name = $"{state.Data.Wavelengths[index]:0} nm";
    }

    public int Index { get; }
    public string Name { get; }

    /// <summary>The LED can go in or out of the fits now (<see cref="SystemModelViewModel.CanEditSetup"/>).</summary>
    public bool CanEdit => _owner.CanEditSetup;

    public void RefreshCanEdit() => OnPropertyChanged(nameof(CanEdit));

    public bool Included
    {
        get => _state.IncludedLeds[Index];
        set
        {
            if (value == _state.IncludedLeds[Index] || _owner.RefusedWhileBusy(() => OnPropertyChanged(nameof(Included)))) return;
            AppServices.Analysis.SetSystemLedIncluded(Index, value);
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private string _fitDiffText = "-";

    public void SetFitDiff(double fd) =>
        FitDiffText = double.IsFinite(fd) ? (fd * 1000).ToString("0.###", CultureInfo.InvariantCulture) : "-";
}

/// <summary>One LED's row of the FS-1 comparison: FS-1's logged value, FS Studio's current value, and the difference.</summary>
public sealed record SystemCompareRowViewModel(string Led, string Fs1, string Studio, string Difference);
