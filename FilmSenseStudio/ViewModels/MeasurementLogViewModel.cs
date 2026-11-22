using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>One row of the measurement history or the recycle bin.</summary>
public sealed class MeasurementLogItem
{
    public MeasurementLogItem(MeasurementLogEntry entry) => Entry = entry;

    public MeasurementLogEntry Entry { get; }
    /// <summary>The user's name when set, else "time · kind".</summary>
    public string Title => Entry.Name ?? $"{Entry.Time:HH:mm:ss}  ·  {Entry.Kind}";
    public string Subtitle
    {
        get
        {
            string when = Entry.Name is null ? $"{Entry.Time:yyyy-MM-dd}" : $"{Entry.Time:yyyy-MM-dd HH:mm:ss}  ·  {Entry.Kind}";
            return string.IsNullOrEmpty(Entry.Detail) ? when : $"{when}  ·  {Entry.Detail}";
        }
    }

    /// <summary>Default name offered when renaming / saving.</summary>
    public string DefaultName => Entry.Name
        ?? $"{Entry.Kind switch { "Real Time" => "FilmSense_Dyn", "Map" => "FilmSense_Map", _ => "FilmSense" }}_{Entry.Time:yyyyMMdd_HHmmss}";
    public string DeletedText => Entry.Deleted is { } d ? $"Deleted {d:yyyy-MM-dd HH:mm}" : "";
    public string ToolTip => $"{Entry.Kind} measurement, {Entry.Time:yyyy-MM-dd HH:mm:ss}. Click to view it in Analysis.";
}

/// <summary>
/// The Measurement panel's log: every measurement is stored automatically (<see cref="MeasurementLog"/>);
/// click one to view it in Analysis, save it to a file, or delete it to the recycle bin.
/// </summary>
public sealed partial class MeasurementLogViewModel : ObservableObject
{
    private readonly DispatcherQueue? _dispatcher = DispatcherQueue.GetForCurrentThread();

    public ObservableCollection<MeasurementLogItem> Items { get; } = new();
    public ObservableCollection<MeasurementLogItem> BinItems { get; } = new();

    /// <summary>What the history list shows: the newest measurement, or all of them (<see cref="ShowAll"/>).</summary>
    public ObservableCollection<MeasurementLogItem> VisibleItems { get; } = new();

    /// <summary>The history list shows every measurement, not just the newest.</summary>
    [ObservableProperty] private bool _showAll;

    partial void OnShowAllChanged(bool value) => RebuildVisible();

    [ObservableProperty] private bool _hasOlder;

    /// <summary>"12 more" on the show-more toggle.</summary>
    [ObservableProperty] private string _olderText = string.Empty;

    private void RebuildVisible()
    {
        VisibleItems.Clear();
        foreach (var item in ShowAll ? Items : Items.Take(1)) VisibleItems.Add(item);
        ActiveSelectionNeeded?.Invoke(this, EventArgs.Empty);   // the rebuilt list lost its selection
    }

    [ObservableProperty] private string _binButtonText = "Recycle bin";
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private bool _isBinEmpty = true;

    public string RetentionText =>
        $"Deleted measurements are kept for {InstrumentSettings.Current.RecycleBinDays} days, then removed for good (set the days above).";

    /// <summary>Id of the measurement currently loaded in Analysis from the history (new measurement or
    /// opened entry); the view keeps that row selected so it always shows which one is loaded.</summary>
    public string? ActiveId { get; private set; }

    /// <summary>Raised when the list is rebuilt or the active entry changes: the view re-selects the active row.</summary>
    public event EventHandler? ActiveSelectionNeeded;

    public void SetActive(string? id)
    {
        ActiveId = id;
        ActiveSelectionNeeded?.Invoke(this, EventArgs.Empty);
    }

    public MeasurementLogItem? ActiveItem => ActiveId is null ? null : Items.FirstOrDefault(i => i.Entry.Id == ActiveId);

    /// <summary>Raised to save an entry's data to a user-chosen file (the view owns the file picker); returns the path, or null.</summary>
    public event Func<byte[], string, Task<string?>>? SaveRequested;

    public MeasurementLogViewModel()
    {
        MeasurementLog.Changed += (_, _) =>
        {
            if (_dispatcher is null || _dispatcher.HasThreadAccess) Reload();
            else _dispatcher.TryEnqueue(Reload);
        };
        MeasurementLog.PurgeExpired();
        Reload();
    }

    public void Reload()
    {
        Items.Clear();
        foreach (var e in MeasurementLog.List()) Items.Add(new MeasurementLogItem(e));
        IsEmpty = Items.Count == 0;
        HasOlder = Items.Count > 1;
        OlderText = Items.Count > 1 ? $"{Items.Count - 1} more" : string.Empty;
        ReloadBin();
        RebuildVisible();
    }

    public void ReloadBin()
    {
        BinItems.Clear();
        foreach (var e in MeasurementLog.ListBin()) BinItems.Add(new MeasurementLogItem(e));
        BinButtonText = BinItems.Count > 0 ? $"Recycle bin ({BinItems.Count})" : "Recycle bin";
        IsBinEmpty = BinItems.Count == 0;
        OnPropertyChanged(nameof(RetentionText));
    }

    /// <summary>Loads a logged measurement into Analysis (same path as a fresh measurement).</summary>
    public bool Open(MeasurementLogItem item)
    {
        var bytes = MeasurementLog.ReadData(item.Entry);
        if (bytes is null) return false;
        AppServices.Analysis.LoadMeasuredBytes(bytes, $"{item.Entry.Kind} {item.Entry.Time:yyyy-MM-dd HH:mm:ss}", MeasurementLog.ImagesFolder(item.Entry));
        SetActive(item.Entry.Id);
        return true;
    }

    public async Task SaveAsync(MeasurementLogItem item)
    {
        var bytes = MeasurementLog.ReadData(item.Entry);
        if (bytes is null || SaveRequested is null) return;
        if (await SaveRequested(bytes, SafeFileName(item.DefaultName)) is { } path)
            MeasurementLog.CopyImages(item.Entry, path);   // a map's camera images go beside it
    }

    public void Rename(MeasurementLogItem item, string? name) => MeasurementLog.Rename(item.Entry, name);

    private static string SafeFileName(string name)
    {
        foreach (char c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    public void Delete(MeasurementLogItem item) => MeasurementLog.Delete(item.Entry);
    public void Restore(MeasurementLogItem item) => MeasurementLog.Restore(item.Entry);
    public void DeletePermanently(MeasurementLogItem item) => MeasurementLog.DeletePermanently(item.Entry);
    public void EmptyBin() => MeasurementLog.EmptyBin();
}
