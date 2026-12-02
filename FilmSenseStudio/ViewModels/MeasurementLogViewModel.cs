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
        ?? $"{Entry.Kind switch { "Real Time" => "FilmSense_Dyn", "Map" => "FilmSense_Map", "Mueller Matrix" => "FilmSense_MM", _ => "FilmSense" }}_{Entry.Time:yyyyMMdd_HHmmss}";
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
    [ObservableProperty] private bool _isEmpty;   // until the first read says so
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

    private bool _loaded;   // the first read (every sidecar) has finished

    public MeasurementLogViewModel()
    {
        MeasurementLog.Changed += (_, e) =>
        {
            if (_dispatcher is null || _dispatcher.HasThreadAccess) Apply(e as MeasurementLogChangedEventArgs);
            else _dispatcher.TryEnqueue(() => Apply(e as MeasurementLogChangedEventArgs));
        };
        _ = LoadAsync();
    }

    /// <summary>The first read of the history (every sidecar) and the bin's purge, off the UI thread.</summary>
    private async Task LoadAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                MeasurementLog.PurgeExpired();
                MeasurementLog.List();
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("Measurement history: the first read failed", ex);
        }
        void Show()
        {
            _loaded = true;
            Reload();   // from the index now
        }
        if (_dispatcher is null || _dispatcher.HasThreadAccess) Show();
        else _dispatcher.TryEnqueue(Show);
    }

    public void Reload()
    {
        Items.Clear();
        foreach (var e in MeasurementLog.List()) Items.Add(new MeasurementLogItem(e));
        ReloadBin();
        RebuildVisible();
        UpdateCounts();
    }

    public void ReloadBin()
    {
        // Read first: its purge may raise BinChanged, which reloads the bin itself (the rows would be added twice).
        var bin = MeasurementLog.ListBin();
        BinItems.Clear();
        foreach (var e in bin) BinItems.Add(new MeasurementLogItem(e));
        UpdateCounts();
        OnPropertyChanged(nameof(RetentionText));
    }

    private void UpdateCounts()
    {
        IsEmpty = Items.Count == 0;
        HasOlder = Items.Count > 1;
        OlderText = Items.Count > 1 ? $"{Items.Count - 1} more" : string.Empty;
        BinButtonText = BinItems.Count > 0 ? $"Recycle bin ({BinItems.Count})" : "Recycle bin";
        IsBinEmpty = BinItems.Count == 0;
    }

    /// <summary>One change from <see cref="MeasurementLog"/>: the one row it concerns, not a re-read of the history.</summary>
    private void Apply(MeasurementLogChangedEventArgs? change)
    {
        if (!_loaded) return;   // the first read, still running, has it
        var e = change?.Entry;
        switch (change?.Change)
        {
            case MeasurementLogChange.Added when e is not null:
                InsertItem(e);
                break;
            case MeasurementLogChange.Renamed when e is not null:
                ReplaceItem(e);
                break;
            case MeasurementLogChange.Deleted when e is not null:
                RemoveItem(e.Id);
                if (!BinItems.Any(i => i.Entry.Id == e.Id)) BinItems.Insert(0, new MeasurementLogItem(e));   // the latest deleted first
                break;
            case MeasurementLogChange.Restored when e is not null:
                RemoveBinItem(e.Id);
                InsertItem(e);
                break;
            case MeasurementLogChange.Removed when e is not null:
                RemoveBinItem(e.Id);
                break;
            case MeasurementLogChange.BinChanged:
                ReloadBin();   // several bin entries went: the bin from the index
                return;
            default:
                Reload();
                return;
        }
        UpdateCounts();
        ActiveSelectionNeeded?.Invoke(this, EventArgs.Empty);   // a changed row may have lost its selection
    }

    // Items is newest first; VisibleItems is all of it (ShowAll) or its first item, kept in step with it.
    private void InsertItem(MeasurementLogEntry e)
    {
        if (Items.Any(i => i.Entry.Id == e.Id)) return;
        int at = 0;
        while (at < Items.Count && Items[at].Entry.Time > e.Time) at++;
        var item = new MeasurementLogItem(e);
        Items.Insert(at, item);
        if (ShowAll) VisibleItems.Insert(at, item);
        else if (at == 0) { VisibleItems.Clear(); VisibleItems.Add(item); }
    }

    private void ReplaceItem(MeasurementLogEntry e)
    {
        int at = IndexOf(Items, e.Id);
        if (at < 0)
        {
            int b = IndexOf(BinItems, e.Id);
            if (b >= 0) BinItems[b] = new MeasurementLogItem(e);
            return;
        }
        var item = new MeasurementLogItem(e);   // a new row: the list shows its new name
        Items[at] = item;
        if (ShowAll) VisibleItems[at] = item;
        else if (at == 0 && VisibleItems.Count > 0) VisibleItems[0] = item;
    }

    private void RemoveItem(string id)
    {
        int at = IndexOf(Items, id);
        if (at < 0) return;
        Items.RemoveAt(at);
        if (ShowAll) VisibleItems.RemoveAt(at);
        else if (at == 0)
        {
            VisibleItems.Clear();
            if (Items.Count > 0) VisibleItems.Add(Items[0]);
        }
    }

    private void RemoveBinItem(string id)
    {
        int at = IndexOf(BinItems, id);
        if (at >= 0) BinItems.RemoveAt(at);
    }

    private static int IndexOf(ObservableCollection<MeasurementLogItem> list, string id)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Entry.Id == id) return i;
        return -1;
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
