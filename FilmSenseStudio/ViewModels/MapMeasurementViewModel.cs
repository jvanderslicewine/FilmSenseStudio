#nullable enable
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Analysis.Mapping;
using FilmSenseStudio.Measurement;
using FilmSenseStudio.Model;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// The Measurement panel's Map page: the recipe (Custom, set up on the page, or a saved one: scan, model,
/// measurement), the stage (position, load, center, move to a point in x, y or r, θ, jog, Z align), the USB
/// camera, and running the map.
/// </summary>
public sealed partial class MapMeasurementViewModel : ObservableObject
{
    private readonly MeasurementViewModel _shared;
    private readonly IFsApiService _api;
    private readonly AnalysisSession _session;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _stageTimer;
    private CancellationTokenSource? _runCts;
    private bool _stagePollInFlight;
    private bool _wasConnected;

    public MapMeasurementViewModel(MeasurementViewModel shared, IFsApiService api, AnalysisSession session)
    {
        _shared = shared;
        _api = api;
        _session = session;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        foreach (var r in MapRecipeStore.LoadAll()) Recipes.Add(r);
        if (!Recipes.Any(r => r.IsSinglePoint))
        {
            var single = MapRecipe.NewSinglePoint(InstrumentSettings.Current.AcquisitionTimeSeconds);
            TrySave(single);
            Recipes.Insert(0, single);
        }
        SelectedRecipe = Recipes.FirstOrDefault(r => r.Id == MapSettings.Current.RecipeId) ?? SinglePoint;
        MapSettings.Current.Changed += (_, _) => _dispatcher.TryEnqueue(OnCoordinatesChanged);

        _stageTimer = _dispatcher.CreateTimer();
        _stageTimer.Interval = TimeSpan.FromSeconds(1);
        _stageTimer.Tick += async (_, _) => await PollStageAsync();

        _shared.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MeasurementViewModel.IsConnected) or nameof(MeasurementViewModel.IsBusy)
                or nameof(MeasurementViewModel.IsAligning) or nameof(MeasurementViewModel.ConnectionState))
                OnInstrumentStateChanged();
        };
        _session.ModelChanged += (_, _) => _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(ModelText)));
        CameraService.Current.StateChanged += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(CameraError));
            OnPropertyChanged(nameof(HasCameraPreview));
            OnPropertyChanged(nameof(ShowPanelCamera));
            CameraChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    // ---------------- Page visibility ----------------

    private bool _isActive, _modeSelected, _panelShown;

    /// <summary>Map is the selected mode.</summary>
    public bool IsActive
    {
        get => _modeSelected;
        set { _modeSelected = value; UpdateActive(); }
    }

    /// <summary>The Measurement panel is on screen.</summary>
    public void SetPanelShown(bool shown)
    {
        _panelShown = shown;
        UpdateActive();
    }

    /// <summary>The Map page is showing: the stage is polled and the camera kept open only then.</summary>
    private void UpdateActive()
    {
        bool active = _modeSelected && _panelShown;
        if (_isActive == active) return;
        _isActive = active;
        if (active) _ = ActivateAsync();
        else
        {
            CameraInGraphs = false;   // leaving Map mode restores the normal layout
            if (!IsRunning) _ = CameraService.Current.CloseAsync();
        }
        UpdateStageTimer();
    }

    private async Task ActivateAsync()
    {
        await ReloadCameraAsync();
        await PollStageAsync();
    }

    private void OnInstrumentStateChanged()
    {
        if (!_shared.IsConnected) { Stage = null; }
        if (_shared.IsConnected != _wasConnected)
        {
            _wasConnected = _shared.IsConnected;
            _ = ReloadCameraAsync();   // another instrument may have another camera
        }
        OnPropertyChanged(nameof(HasStage));
        OnPropertyChanged(nameof(ShowNoStage));
        OnPropertyChanged(nameof(NoStageText));
        UpdateStageTimer();
        NotifyCanExecuteChanged();
    }

    public void NotifyCanExecuteChanged()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        LoadPositionCommand.NotifyCanExecuteChanged();
        CenterCommand.NotifyCanExecuteChanged();
        MoveToCommand.NotifyCanExecuteChanged();
        AlignZCommand.NotifyCanExecuteChanged();
        HomeXYCommand.NotifyCanExecuteChanged();
        HomeZCommand.NotifyCanExecuteChanged();
        JogCommand.NotifyCanExecuteChanged();
        MoveZCommand.NotifyCanExecuteChanged();
        SamplePositionCommand.NotifyCanExecuteChanged();
        JogZCommand.NotifyCanExecuteChanged();
    }

    // ---------------- Recipes ----------------

    /// <summary>Single Point (first, always there) and the saved recipes, by name.</summary>
    public ObservableCollection<MapRecipe> Recipes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBuiltIn), nameof(IsNamedRecipe))]
    private MapRecipe? _selectedRecipe;

    partial void OnSelectedRecipeChanged(MapRecipe? value)
    {
        if (value is not null) MapSettings.Current.RecipeId = value.Id;
        RaiseRecipeText();
        // A recipe's model loads into Analysis only when its measurement starts (StartAsync), never on choosing it.
        StartCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The built-in recipe that measures one point where the stage is: the Map page sets its model; it measures
    /// with the Single page's measurement type, time and high accuracy (the same controls show for it).</summary>
    public MapRecipe SinglePoint => Recipes.First(r => r.IsSinglePoint);

    /// <summary>The built-in recipe the page's own controls change.</summary>
    private MapRecipe Edited => SinglePoint;

    /// <summary>Single Point: set up right on the page.</summary>
    public bool IsBuiltIn => SelectedRecipe?.IsBuiltIn == true;

    public bool IsNamedRecipe => SelectedRecipe is { IsBuiltIn: false };

    public string ScanText => SelectedRecipe is { IsSinglePoint: true } ? "—"
        : SelectedRecipe is { } r ? r.Summary(ScanPatternGenerator.Generate(r).Count)
        : string.Empty;

    /// <summary>The scan's full description, behind the info icon (none for Single Point).</summary>
    public string ScanDetails => SelectedRecipe is { IsSinglePoint: false } r ? r.Details(ScanPatternGenerator.Generate(r).Count) : string.Empty;

    public bool HasScanDetails => SelectedRecipe is { IsSinglePoint: false };

    /// <summary>The recipe's model by name; an unnamed one (the recipe's, or else the one in Analysis) is "Current".</summary>
    public string ModelText =>
        SelectedRecipe?.ModelName is { Length: > 0 } name ? name
        : SelectedRecipe?.ModelJson is { Length: > 0 } || (_session.Model?.Layers.Count ?? 0) > 0 ? "Current"
        : "None";

    public string MeasurementText => SelectedRecipe?.MeasurementSummary() ?? string.Empty;

    private void SaveEdited()
    {
        TrySave(Edited);
        RaiseRecipeText();
    }

    /// <summary>Points the stage cannot reach (from the last stage reading), as a warning line; empty when none.</summary>
    public string ReachWarning
    {
        get
        {
            if (SelectedRecipe is not { IsSinglePoint: false } r || Stage is not { RangeDefined: true } st) return string.Empty;
            var pts = ScanPatternGenerator.Generate(r);
            var (ox, oy) = MapScanRunner.Origin(r, pts, st);
            int far = pts.Count(q => !st.Reaches(q.X + ox, q.Y + oy));
            return far == 0 ? string.Empty
                : $"{far} point{(far == 1 ? " is" : "s are")} beyond the stage's reach and will be skipped.";
        }
    }

    private void RaiseRecipeText()
    {
        OnPropertyChanged(nameof(ScanText));
        OnPropertyChanged(nameof(ScanDetails));
        OnPropertyChanged(nameof(HasScanDetails));
        OnPropertyChanged(nameof(ModelText));
        OnPropertyChanged(nameof(MeasurementText));
        OnPropertyChanged(nameof(ReachWarning));
        OnPropertyChanged(nameof(ShowNoStage));
    }

    /// <summary>
    /// Saves a recipe, adding it (or replacing the one with its Id), and selects it. Its model stays out of
    /// Analysis until its measurement starts.
    /// </summary>
    public void SaveRecipe(MapRecipe r)
    {
        TrySave(r);
        if (Recipes.FirstOrDefault(x => x.Id == r.Id) is { } old) Recipes.Remove(old);
        // After Single Point, by name (a renamed recipe moves).
        int at = 1;
        while (at < Recipes.Count && string.Compare(Recipes[at].Name, r.Name, StringComparison.CurrentCultureIgnoreCase) < 0) at++;
        Recipes.Insert(Math.Min(at, Recipes.Count), r);
        SelectedRecipe = r;
        OnPropertyChanged(nameof(IsBuiltIn));
        OnPropertyChanged(nameof(IsNamedRecipe));
        RaiseRecipeText();
    }

    public void DeleteRecipe(MapRecipe r)
    {
        if (r.IsBuiltIn) return;
        try { MapRecipeStore.Delete(r.Id); }
        catch (Exception ex) { AppLog.Error("Deleting a map recipe failed", ex); }
        Recipes.Remove(r);
        if (SelectedRecipe is null || !Recipes.Contains(SelectedRecipe)) SelectedRecipe = SinglePoint;
    }

    private static void TrySave(MapRecipe r)
    {
        try { MapRecipeStore.Save(r); }
        catch (Exception ex) { AppLog.Error($"Saving map recipe '{r.Name}' failed", ex); }
    }

    /// <summary>A name not yet used ("Copy of X", "Copy of X (2)").</summary>
    public string UniqueName(string wanted)
    {
        string name = wanted;
        for (int k = 2; Recipes.Any(r => string.Equals(r.Name, name, StringComparison.CurrentCultureIgnoreCase)); k++)
            name = $"{wanted} ({k})";
        return name;
    }

    /// <summary>A new recipe for "+ New Recipe": the defaults, with Single Point's acquisition time.</summary>
    public MapRecipe NewRecipe() => new() { Name = UniqueName("New recipe"), AcquisitionTime = SinglePoint.AcquisitionTime };

    // ---------------- Single Point's model (a named recipe chooses its model in its editor) ----------------

    /// <summary>Uses (and keeps in the built-in recipe) the model now in Analysis.</summary>
    public void UseAnalysisModel()
    {
        if ((_session.Model?.Layers.Count ?? 0) == 0)
        {
            Status = "There is no model in Analysis.";
            return;
        }
        Edited.ModelJson = _session.ModelToJson();
        Edited.ModelName = null;   // shown as "Current": Analysis models carry no name
        SaveEdited();
    }

    /// <summary>Keeps a model in the built-in recipe (a model file or a prebuilt one); it loads into Analysis when the
    /// measurement starts.</summary>
    public void UseModel(ModelObject model, string name)
    {
        Edited.ModelJson = AnalysisSession.ModelToJson(model);
        Edited.ModelName = name;
        SaveEdited();
    }

    /// <summary>The built-in recipe keeps no model: the data is fit with whatever is in Analysis.</summary>
    public void ClearModel()
    {
        Edited.ModelJson = null;
        Edited.ModelName = null;
        SaveEdited();
    }

    private void LoadModelIntoAnalysis(string json)
    {
        try
        {
            AppShortcuts.OpenModelRequested?.Invoke(AnalysisSession.ModelFromJson(json));
        }
        catch (Exception ex)
        {
            AppLog.Error("Loading the map recipe's model failed", ex);
            Status = $"The recipe's model could not be loaded: {ex.Message}";
        }
    }

    // ---------------- Stage ----------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StageText), nameof(HasStage), nameof(ReachWarning))]
    private FsStageState? _stage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(LoadPositionCommand), nameof(CenterCommand), nameof(MoveToCommand),
        nameof(AlignZCommand), nameof(HomeXYCommand), nameof(HomeZCommand), nameof(JogCommand),
        nameof(MoveZCommand), nameof(SamplePositionCommand), nameof(JogZCommand))]
    private bool _stageBusy;

    /// <summary>The connected instrument has the FS-API stage commands (firmware 9.02 with a mapping stage).</summary>
    public bool HasStage => _shared.IsConnected && _api.Api2Info?.SupportsStage == true;

    /// <summary>A map recipe without a stage to run it (Single Point needs none).</summary>
    public bool ShowNoStage => !HasStage && SelectedRecipe is { IsSinglePoint: false };

    public string NoStageText => !_shared.IsConnected
        ? "Connect to an instrument with a mapping stage."
        : "This recipe needs a mapping stage, and this instrument has none that FS Studio can drive (it needs firmware 9.02 or later). Single Point measures without one.";

    /// <summary>Stage coordinates (Options): r, θ (θ counterclockwise from +X) instead of x, y.</summary>
    public bool PolarCoordinates => MapSettings.Current.PolarCoordinates;

    /// <summary>The stage position in the chosen coordinates, with Z.</summary>
    public string StageText
    {
        get
        {
            if (Stage is not { } s) return "—";
            var c = CultureInfo.CurrentCulture;
            string xy;
            if (PolarCoordinates)
            {
                double r = Math.Sqrt(s.X * s.X + s.Y * s.Y);
                double t = r < 1e-6 ? 0 : Math.Atan2(s.Y, s.X) * 180 / Math.PI;
                xy = $"R {r.ToString("0.00", c)} mm   θ {t.ToString("0.0", c)}°";
            }
            else
            {
                xy = $"X {s.X.ToString("0.00", c)}   Y {s.Y.ToString("0.00", c)} mm";
            }
            return xy + (float.IsFinite(s.Z) ? $"   ·   Z {s.Z.ToString("0.000", c)} mm" : "") + (s.Homed ? "" : "   (not homed)");
        }
    }

    private bool CanUseStage() => HasStage && !StageBusy && !IsRunning && !_shared.IsBusy;

    private bool _hardwareStatusShown;

    /// <summary>The Dashboard's Hardware Status is on screen: the stage is polled for it too, in any mode.</summary>
    public void SetHardwareStatusShown(bool shown)
    {
        _hardwareStatusShown = shown;
        UpdateStageTimer();
        if (shown) _ = PollStageAsync();
    }

    private void UpdateStageTimer()
    {
        bool on = (_isActive || _hardwareStatusShown) && _shared.IsConnected;
        if (on && !_stageTimer.IsRunning) _stageTimer.Start();
        else if (!on && _stageTimer.IsRunning) _stageTimer.Stop();
    }

    private bool _hadStage;

    /// <summary>Reads the stage now (Motor Movement opening), unless something has the instrument.</summary>
    public Task RefreshStageAsync() => PollStageAsync();

    private async Task PollStageAsync()
    {
        // The firmware's command list arrives a moment after the connection opens.
        if (HasStage != _hadStage)
        {
            _hadStage = HasStage;
            OnPropertyChanged(nameof(HasStage));
            OnPropertyChanged(nameof(ShowNoStage));
            OnPropertyChanged(nameof(NoStageText));
            NotifyCanExecuteChanged();
            await ReloadCameraAsync();
        }
        // GetStage would stop live alignment, and the instrument answers busy while it measures or moves.
        if (_stagePollInFlight || StageBusy || IsRunning || _shared.IsBusy || _shared.IsAligning || _shared.Dynamic.IsRunning || !HasStage) return;
        _stagePollInFlight = true;
        try
        {
            Stage = await _api.GetStageAsync() ?? Stage;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Stage poll failed: {ex.Message}");
        }
        finally
        {
            _stagePollInFlight = false;
        }
    }

    /// <summary>The user moved the stage (not a map run): Hardware Status comes to the front to show where it is.</summary>
    public event EventHandler? StageMoveStarted;

    /// <summary>Runs one stage action with the buttons disabled and live alignment stopped; shows its outcome. True = done.</summary>
    private async Task<bool> StageActionAsync(string doing, Func<Task<FsApiResult<FsStageState>>> action)
    {
        StageBusy = true;
        Status = doing;
        StageMoveStarted?.Invoke(this, EventArgs.Empty);
        try
        {
            await _shared.StopAlignmentIfActiveAsync();
            var r = await action();
            if (r.Value is { } st) Stage = st;
            Status = r.Ok ? string.Empty : Describe(r.Status);
            return r.Ok;
        }
        catch (Exception ex)
        {
            Status = $"The stage did not respond: {ex.Message}";
            return false;
        }
        finally
        {
            StageBusy = false;
        }
    }

    /// <summary>
    /// Before a measurement where the stage is (Single, Real Time, Single Point): at the load position nothing is under
    /// the beam, so the sample goes to the center first. Returns why it couldn't, or null (moved, not at load, or the
    /// position couldn't be read: the Z align then finds out).
    /// </summary>
    internal async Task<string?> MoveOffLoadAsync(Action<string> progress)
    {
        if (await SafeGetStageAsync() is not { AtLoad: true }) return null;
        progress("Moving the sample from the load position to the center…");
        StageMoveStarted?.Invoke(this, EventArgs.Empty);
        await _shared.StopAlignmentIfActiveAsync();
        var r = await _api.StageMoveToAsync(0, 0);
        if (r.Value is { } st) Stage = st;
        return r.Ok ? null : $"The sample is at the load position and couldn't be moved to the center: {Describe(r.Status)}";
    }

    /// <summary>Asks, for Single Point with the stage off the center, where to measure (shown the position).</summary>
    public Func<string, Task<SinglePointPlace>>? PlaceRequested { get; set; }

    /// <summary>The spot last chosen as "measure here", so the same spot isn't asked about again.</summary>
    private (double X, double Y)? _measureHere;

    /// <summary>Single Point off the center (and not at load, which goes to the center by itself): measure where the
    /// stage is, or move to the center first. False = cancelled, or the move failed.</summary>
    private async Task<bool> ChooseSinglePointPlaceAsync()
    {
        if (await SafeGetStageAsync() is not { AtLoad: false, AtCenter: false } st) return true;
        Stage = st;
        if (_measureHere is { } h && Math.Sqrt((h.X - st.X) * (h.X - st.X) + (h.Y - st.Y) * (h.Y - st.Y)) <= 0.5) return true;
        var place = PlaceRequested is null ? SinglePointPlace.Here : await PlaceRequested(PositionText(st.X, st.Y));
        switch (place)
        {
            case SinglePointPlace.Here:
                _measureHere = (st.X, st.Y);
                return true;
            case SinglePointPlace.Center:
                return await StageActionAsync("Moving to the center…", () => _api.StageMoveToAsync(0, 0));
            default:
                return false;
        }
    }

    /// <summary>"(12.5, −30.0) mm" or "R 32.5 mm, θ −67.4°", in the coordinates set in Options.</summary>
    public string PositionText(double x, double y)
    {
        var c = CultureInfo.CurrentCulture;
        if (!PolarCoordinates) return $"({x.ToString("0.0", c)}, {y.ToString("0.0", c)}) mm";
        double r = Math.Sqrt(x * x + y * y);
        double t = r < 1e-6 ? 0 : Math.Atan2(y, x) * 180 / Math.PI;
        return $"R {r.ToString("0.0", c)} mm, θ {t.ToString("0.0", c)}°";
    }

    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private Task LoadPositionAsync() => StageActionAsync("Moving to the load position…", () => _api.StageHomeAsync(FsStageHome.Load));

    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private Task CenterAsync() => StageActionAsync("Moving to the center…", () => _api.StageMoveToAsync(0, 0));

    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private Task HomeXYAsync() => StageActionAsync("Homing the stage…", () => _api.StageHomeAsync(FsStageHome.HomeXY));

    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private Task HomeZAsync() => StageActionAsync("Homing Z…", () => _api.StageHomeAsync(FsStageHome.HomeZ));

    /// <summary>The Options setting changed: the readout and Move to… follow it.</summary>
    private void OnCoordinatesChanged()
    {
        OnPropertyChanged(nameof(PolarCoordinates));
        OnPropertyChanged(nameof(StageText));
        OnPropertyChanged(nameof(MoveAHeader));
        OnPropertyChanged(nameof(MoveBHeader));
        OnPropertyChanged(nameof(MoveAShort));
        OnPropertyChanged(nameof(MoveBShort));
        PrefillMoveTo();
    }

    public string MoveAHeader => PolarCoordinates ? "R (mm)" : "X (mm)";

    /// <summary>Short labels for the one-line Move to (large camera view).</summary>
    public string MoveAShort => PolarCoordinates ? "R" : "X";

    public string MoveBShort => PolarCoordinates ? "θ°" : "Y";

    public string MoveBHeader => PolarCoordinates ? "θ (°, counterclockwise from +X)" : "Y (mm)";

    [ObservableProperty]
    private double _moveA;

    [ObservableProperty]
    private double _moveB;

    /// <summary>Fills the move-to boxes with the current position, in the chosen coordinates.</summary>
    public void PrefillMoveTo()
    {
        if (Stage is not { } s) return;
        if (float.IsFinite(s.Z)) MoveZ = Math.Round(s.Z, 3);
        if (PolarCoordinates)
        {
            double r = Math.Sqrt(s.X * s.X + s.Y * s.Y);
            MoveA = Math.Round(r, 2);
            MoveB = Math.Round(r < 1e-6 ? 0 : Math.Atan2(s.Y, s.X) * 180 / Math.PI, 1);
        }
        else
        {
            MoveA = Math.Round(s.X, 2);
            MoveB = Math.Round(s.Y, 2);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private async Task MoveToAsync()
    {
        double a = MoveA, b = MoveB;
        if (!double.IsFinite(a) || !double.IsFinite(b)) { Status = "Enter both coordinates."; return; }
        double x = a, y = b;
        if (PolarCoordinates)
        {
            double t = b * Math.PI / 180;
            x = a * Math.Cos(t);
            y = a * Math.Sin(t);
        }
        if (Stage is { } s && !s.Reaches(x, y))
        {
            Status = $"({x:0.0}, {y:0.0}) mm is beyond the stage's reach.";
            return;
        }
        await StageActionAsync($"Moving to ({x:0.0}, {y:0.0}) mm…", () => _api.StageMoveToAsync((float)x, (float)y));
    }

    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private async Task AlignZAsync()
    {
        StageBusy = true;
        Status = "Aligning Z…";
        StageMoveStarted?.Invoke(this, EventArgs.Empty);
        try
        {
            // At the load position nothing is under the beam: go to the center first, then align there.
            if (await MoveOffLoadAsync(s => Status = s) is { } failed) { Status = failed; return; }
            Status = "Aligning Z…";
            (_, Status) = await ZAlignAsync(s => Status = s);
        }
        catch (Exception ex)
        {
            Status = $"The stage did not respond: {ex.Message}";
        }
        finally
        {
            StageBusy = false;
        }
    }

    /// <summary>
    /// The stage's Z auto-align (Align Z, and the start of every Single and Real Time measurement): from the current
    /// height first; when that fails, again from the sample position, searching the Z range for signal when there is
    /// none there. Returns whether it aligned and what to say about it (empty when nothing).
    /// </summary>
    /// <param name="progress">Takes the status while the slower second attempt runs.</param>
    internal async Task<(bool Aligned, string Message)> ZAlignAsync(Action<string> progress)
    {
        await _shared.StopAlignmentIfActiveAsync();
        var r = await _api.StageAutoAlignAsync(fromNominal: false);
        if (r.Ok && r.Value is { Aligned: false, Result: 1 })
        {
            // Too far off: start again from the nominal height and, with no signal there, search the Z range for it.
            progress("Aligning Z from the sample position (with no signal there, it searches down from the top of the Z range; this can take a minute)…");
            r = await _api.StageAutoAlignAsync(fromNominal: true, searchIfNoSignal: true);
        }
        if (r.Value?.Stage is { } st) Stage = st;
        string message = !r.Ok ? Describe(r.Status)
            : r.Value!.Aligned ? (r.Value.Searched ? "There was no signal, so Z was searched from the top of its range; aligned where the signal appeared." : string.Empty)
            : r.Value.Result == 2 ? "Z align was cancelled."
            : r.Value.ZHomed ? "Z align failed: a Z move hit a limit during the search, so Z was homed to keep its height right. Check the sample and try again."
            : r.Value.NoSignal ? "No signal anywhere in the Z range: check that a sample is on the stage under the beam."
            : "Z align failed: check that a sample is under the beam.";
        return (r.Ok && r.Value!.Aligned, message);
    }

    // ---- Z (height) by hand: the instrument's Home and Sample Position buttons, a height to go to, and a jog ----

    /// <summary>Move to…: the Z height (mm).</summary>
    [ObservableProperty]
    private double _moveZ;

    /// <summary>Z jog step (mm): the instrument's arrow keys move Z by 0.05 mm.</summary>
    public const double ZJogStep = 0.05;

    /// <summary>How far inside the Z range a height must be (mm): its ends are the limit switches, and a move that
    /// stops on one leaves the instrument's height reading wrong (it only updates after a complete move).</summary>
    private const double ZLimitMargin = 0.25;

    /// <summary>Moves Z to <paramref name="z"/> mm, a margin inside the stage's Z range (when the range is defined).</summary>
    private async Task MoveZToAsync(double z, string doing)
    {
        if (!double.IsFinite(z)) { Status = "Enter a Z height."; return; }
        if (Stage is { } s && s.ZMax - s.ZMin > 2 * ZLimitMargin
            && (z < s.ZMin + ZLimitMargin - 1e-6 || z > s.ZMax - ZLimitMargin + 1e-6))
        {
            Status = $"Z must be between {s.ZMin + ZLimitMargin:0.###} and {s.ZMax - ZLimitMargin:0.###} mm: the ends of the range are the limit switches (Home Z goes to the end).";
            return;
        }
        await StageActionAsync(doing, () => _api.StageMoveZAsync((float)z));
        if (Stage is { } now && float.IsFinite(now.Z)) MoveZ = Math.Round(now.Z, 3);
    }

    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private Task MoveZAsync() => MoveZToAsync(MoveZ, $"Moving Z to {MoveZ:0.000} mm…");

    /// <summary>Z to the Nominal Sample Thickness (the instrument's Sample Position button).</summary>
    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private Task SamplePositionAsync() => Stage is { } s
        ? MoveZToAsync(s.NominalZ, $"Moving Z to the sample position ({s.NominalZ:0.000} mm)…")
        : Task.CompletedTask;

    /// <summary>"Up" raises Z by <see cref="ZJogStep"/>, "Down" lowers it.</summary>
    [RelayCommand(CanExecute = nameof(CanJog))]
    private Task JogZAsync(string? direction) => Stage is { } s && float.IsFinite(s.Z) && direction is "Up" or "Down"
        ? MoveZToAsync(Math.Round(s.Z + (direction == "Up" ? ZJogStep : -ZJogStep), 4), $"Moving Z {(direction == "Up" ? "up" : "down")} {ZJogStep} mm…")
        : Task.CompletedTask;

    private static readonly double[] JogSteps = { 0.1, 1.0, 5.0 };

    /// <summary>Jog step (mm) for the arrows.</summary>
    public double JogStep => JogSteps[Math.Clamp(JogStepIndex, 0, JogSteps.Length - 1)];

    /// <summary>The jog step choice (0.1, 1 or 5 mm), shared by the Map panel and the large camera view.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JogStep))]
    private int _jogStepIndex = 1;

    partial void OnJogStepIndexChanged(int value)
    {
        if (value < 0 || value >= JogSteps.Length) JogStepIndex = 1;
    }

    /// <summary>Jogs in the camera's frame: "Up", "Down", "Left", "Right" (cmd 43, as the instrument's jog buttons).</summary>
    [RelayCommand(CanExecute = nameof(CanJog))]
    private async Task JogAsync(string? direction)
    {
        float s = (float)JogStep;
        (float dx, float dy) = direction switch
        {
            "Up" => (0f, s),
            "Down" => (0f, -s),
            "Left" => (-s, 0f),
            "Right" => (s, 0f),
            _ => (0f, 0f),
        };
        if (dx == 0 && dy == 0) return;
        StageBusy = true;
        StageMoveStarted?.Invoke(this, EventArgs.Empty);
        try
        {
            await _shared.StopAlignmentIfActiveAsync();
            if (!await _api.JogStageAsync(dx, dy)) Status = "The stage did not move.";
            else Status = string.Empty;
            Stage = await _api.GetStageAsync() ?? Stage;
        }
        catch (Exception ex)
        {
            Status = $"The stage did not respond: {ex.Message}";
        }
        finally
        {
            StageBusy = false;
        }
    }

    private bool CanJog(string? direction) => CanUseStage();

    private static string Describe(FsApiStatus s) => s switch
    {
        FsApiStatus.Busy => "The instrument is busy.",
        FsApiStatus.BadArgument => "That position is beyond the stage's reach.",
        FsApiStatus.NotSupported or FsApiStatus.NotAvailable => "This instrument has no mapping stage FS Studio can drive.",
        FsApiStatus.HardwareFault => "The stage reported a motor fault.",
        FsApiStatus.CommFailure => "The connection to the instrument was lost.",
        _ => $"The stage refused ({s}).",
    };

    // ---------------- Camera (chosen and calibrated in Camera Calibration) ----------------

    /// <summary>This instrument's camera calibration, or null (no camera set up).</summary>
    public CameraCalibration? Calibration { get; private set; }

    /// <summary>The camera opened or closed, or its calibration changed: the view redraws the preview.</summary>
    public event EventHandler? CameraChanged;

    public string? CameraError => CameraService.Current.Error;

    public bool HasCameraPreview => CameraService.Current.Player is not null;

    /// <summary>The Map panel's own preview: hidden while the large view has the stream (one view at a time).</summary>
    public bool ShowPanelCamera => HasCameraPreview && !CameraInGraphs;

    /// <summary>The large camera view with the stage controls, in the graph window (closed = the normal layout).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPanelCamera))]
    private bool _cameraInGraphs;

    partial void OnCameraInGraphsChanged(bool value)
    {
        if (value) PrefillMoveTo();
        CameraChanged?.Invoke(this, EventArgs.Empty);   // the stream moves to the other view
    }

    /// <summary>A camera is set up for this instrument (chosen in Camera Setup).</summary>
    public bool HasCamera => Calibration is { CameraId.Length: > 0 };

    /// <summary>The button by System Calibration: "Camera Setup" until a camera is chosen, then "Camera Calibration".</summary>
    public string CameraButtonText => HasCamera ? "Camera Calibration…" : "Camera Setup…";

    /// <summary>Calibrations are kept per instrument (its serial number).</summary>
    public string InstrumentKey => _api.Api2Info?.Serial is { Length: > 0 } s ? s : InstrumentSettings.Current.Address;

    /// <summary>Loads this instrument's calibration and opens its camera (when the page shows).</summary>
    public async Task ReloadCameraAsync()
    {
        // The serial number arrives with the firmware's command list, a moment after the connection opens.
        Calibration = _shared.IsConnected && _api.Api2Info is not null ? CameraCalibrationStore.Load(InstrumentKey) : null;
        OnPropertyChanged(nameof(HasCamera));
        OnPropertyChanged(nameof(CameraButtonText));
        if (_isActive && Calibration is { CameraId.Length: > 0 } c) await CameraService.Current.OpenAsync(c.CameraId);
        else if (!IsRunning) await CameraService.Current.CloseAsync();
        CameraChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A click on the camera image: the stage brings that spot under the beam.</summary>
    public async Task MoveToImagePointAsync(double u, double v)
    {
        if (Calibration is { HasStage: false })
        {
            // Said in the Instrument panel's status line, only when someone tries it.
            _shared.StatusNote = "To move by clicking the image, calibrate the stage to the camera (Camera Calibration).";
            return;
        }
        if (Calibration is not { } cal || !CanUseStage()) return;
        var st = await SafeGetStageAsync();
        if (st is null) { Status = "The stage position could not be read."; return; }
        var (x, y) = cal.SampleAt(st.X, st.Y, u, v);
        if (!st.Reaches(x, y)) { Status = "That spot is beyond the stage's reach."; return; }
        await StageActionAsync($"Moving to ({x:0.00}, {y:0.00}) mm…", () => _api.StageMoveToAsync((float)x, (float)y));
    }

    // ---------------- Run ----------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(LoadPositionCommand), nameof(CenterCommand),
        nameof(MoveToCommand), nameof(AlignZCommand), nameof(HomeXYCommand), nameof(HomeZCommand), nameof(JogCommand),
        nameof(MoveZCommand), nameof(SamplePositionCommand), nameof(JogZCommand))]
    private bool _isRunning;

    // While a map runs the camera views are fixed on the picture of each point; after it they go back to the live image.
    partial void OnIsRunningChanged(bool value) => CameraChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>While a map runs: the camera's picture of the last point reached (null until the first).</summary>
    public CameraStill? RunImage { get; private set; }

    /// <summary>"Point 7  ·  X 12.5  Y -30.0 mm", the label on <see cref="RunImage"/>.</summary>
    public string RunImageLabel { get; private set; } = string.Empty;

    [ObservableProperty]
    private string _progressText = string.Empty;

    /// <summary>The page's own status line (stage outcomes, why a map didn't start); empty when nothing to say.</summary>
    [ObservableProperty]
    private string _status = string.Empty;

    /// <summary>Points the last map left out, one per line.</summary>
    [ObservableProperty]
    private string _skippedText = string.Empty;

    // Single Point measures with or without a stage; a map needs one.
    private bool CanStart() => _shared.IsConnected && !IsRunning && !StageBusy && !_shared.IsBusy && !_shared.CalibrationRequiredNow
        && SelectedRecipe is { AcquisitionTime: > 0 } r && (r.IsSinglePoint || (HasStage && ScanPatternGenerator.Validate(r) is null));

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (SelectedRecipe is not { } recipe) return;
        if (recipe.IsSinglePoint)
        {
            // One measurement where the stage is (from the load position: the center), exactly as the Single page
            // takes it (its measurement type, time and high accuracy; Z align first), with this recipe's model.
            Status = string.Empty;
            SkippedText = string.Empty;
            ProgressText = string.Empty;
            if (_shared.IsTransmissionMeasurement)
            {
                Status = "Transmission intensity measurements aren't available from the instrument yet.";
                return;
            }
            if (!await ChooseSinglePointPlaceAsync()) return;
            if (recipe.ModelJson is { Length: > 0 } model) LoadModelIntoAnalysis(model);
            await _shared.Single.MeasureWithAsync(_shared.AcquisitionTimeSeconds, _shared.HighAccuracy, _shared.MeasurementLogDetail);
            Stage = await SafeGetStageAsync() ?? Stage;
            return;
        }
        if (recipe.MeasurementType != MapMeasurementType.Ellipsometry)
        {
            Status = "Transmission intensity measurements aren't available from the instrument yet: set the recipe's measurement to Ellipsometry.";
            return;
        }
        if (recipe.ModelJson is { Length: > 0 } json) LoadModelIntoAnalysis(json);
        bool simulate = AppServices.Instrument.UseSimulation;
        if (simulate && (_session.Model?.Layers.Count ?? 0) == 0)
        {
            Status = "Simulation makes each point's data from the Analysis model: load or build one first.";
            return;
        }
        bool images = recipe.SaveImages && CameraService.Current.IsOpen;
        int? none = _shared.Models.FirstOrDefault(m => m.Name.Contains("none", StringComparison.OrdinalIgnoreCase))?.Index;

        RunImage = null;
        RunImageLabel = "Waiting for the first point";
        IsRunning = true;
        _shared.IsBusy = true;
        Status = recipe.SaveImages && !images ? "No camera is open: the map runs without images." : string.Empty;
        SkippedText = string.Empty;
        ProgressText = "Starting…";
        _runCts = new CancellationTokenSource();
        MapRunResult result;
        try
        {
            await _shared.StopAlignmentIfActiveAsync();
            var progress = new Progress<MapRunProgress>(p =>
            {
                ProgressText = p.Index >= p.Count
                    ? p.Step
                    : $"Point {p.Index + 1} / {p.Count}  ({p.X:0.0}, {p.Y:0.0})  ·  {p.Step}" +
                      (p.Remaining is { } r ? $"  ·  about {MapScanRunner.Duration(r)} left" : "");
                if (p.Image is { } image)
                {
                    RunImage = image;
                    RunImageLabel = $"Point {p.Index + 1}  ·  X {p.X:0.0}  Y {p.Y:0.0} mm";
                    CameraChanged?.Invoke(this, EventArgs.Empty);
                }
            });
            result = await new MapScanRunner(_api, _session).RunAsync(recipe,
                none, images, simulate, progress, _runCts.Token);
        }
        catch (Exception ex)
        {
            AppLog.Error("Map run failed", ex);
            result = new MapRunResult { Error = ex.Message };
        }
        finally
        {
            _runCts.Dispose();
            _runCts = null;
            _shared.IsBusy = false;
            RunImage = null;
            IsRunning = false;
            if (!_isActive) _ = CameraService.Current.CloseAsync();   // left the Map page during the run
        }

        int total = ScanPatternGenerator.Generate(recipe).Count;
        // Progress shows on the map itself; the panel keeps only what went wrong (the large view's line has the rest).
        ProgressText = result.Error is not null ? $"Stopped: {result.Error}"
            : result.Stopped ? $"Cancelled after {result.Measured} of {total} points."
            : $"Done: {result.Measured} point{(result.Measured == 1 ? "" : "s")} in {MapScanRunner.Duration(result.Elapsed)}.";
        if (result.Note is { } note) Status = note;
        if (result.Error is { } error) Status = $"The map stopped after {result.Measured} of {total} points: {error}";
        if (result.Skipped.Count > 0)
            SkippedText = $"Left out ({result.Skipped.Count}):\n" + string.Join("\n", result.Skipped.Take(12))
                + (result.Skipped.Count > 12 ? $"\n… and {result.Skipped.Count - 12} more" : "");
        Stage = await SafeGetStageAsync() ?? Stage;

        // Keep the map (a stopped one too) in the measurement history, with its camera images.
        MeasurementLogEntry? logged = null;
        if (result.Map is { Points.Count: > 0 } map)
        {
            string detail = $"{recipe.Name}  ·  {map.Points.Count} points  ·  {recipe.MeasurementSummary()}" + (simulate ? "  ·  Simulation" : "");
            logged = _shared.LogMeasurement(Encoding.UTF8.GetBytes(DataWriter.WriteMap(map)), "Map", detail, result.ImagesFolder);
        }
        else if (result.ImagesFolder is { } dir)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        await _shared.PromptNameAsync(logged);
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        _runCts?.Cancel();
        ProgressText = "Cancelling after this step…";
        // Said on the map, where the run's progress shows (the runner's next update is its end).
        if (_session.CurrentMap is { IsLive: true } live) _session.SetLiveMapProgress(live, live.LiveTarget, "Cancelling after this step…");
    }

    private async Task<FsStageState?> SafeGetStageAsync()
    {
        try { return await _api.GetStageAsync(); }
        catch { return null; }
    }

    // ---------------- Pattern files ----------------

    public MapRecipe ImportPattern(string path)
    {
        var p = ScanPatternFile.Read(path);
        p.Name = UniqueName(p.Name);
        SaveRecipe(p);
        return p;
    }

    public void ExportPattern(string path)
    {
        if (SelectedRecipe is { } r) ScanPatternFile.Write(path, r);
    }
}

/// <summary>Where Single Point measures when the stage is off the center.</summary>
public enum SinglePointPlace
{
    Cancel,
    Here,
    Center,
}
