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
    private FsApiInfo? _cameraForInfo;   // the instrument info the camera was last loaded for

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
        // Selecting a map point shows its camera picture (when the map has them) in the camera views.
        _session.MapSelectionChanged += (_, _) => _dispatcher.TryEnqueue(async () => await UpdatePointImageAsync());
        _session.MapChanged += (_, _) => _dispatcher.TryEnqueue(async () => { _liveForPath = null; await UpdatePointImageAsync(); });
        // A new measurement elsewhere (Real Time): the last map's lines go too (this page's Start resets them itself).
        _session.ClearedForNewMeasurement += (_, _) => { if (!IsRunning) { SkippedText = string.Empty; ProgressText = string.Empty; } };
        StageMoveStarted += (_, _) => ShowLiveCamera();   // moving the stage: the live image matters again
        CameraService.Current.StateChanged += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(CameraError));
            OnPropertyChanged(nameof(HasCameraPreview));
            OnPropertyChanged(nameof(ShowPanelCamera));
            CameraChanged?.Invoke(this, EventArgs.Empty);
        });
        // Raised as each connect handshake settles: only then is it known whether the instrument has a stage, and its
        // serial number (which names its camera). "Connected" comes before that, with no instrument info yet.
        _api.ControlStateChanged += (_, _) => _dispatcher.TryEnqueue(OnInstrumentStateChanged);
        RefreshStageSystem();
    }

    // ---------------- An instrument with or without a mapping stage ----------------

    /// <summary>
    /// The instrument has a mapping stage: the connected one once its connect handshake has said, otherwise the one last
    /// connected (unknown = yes). Without one (no translator, Trans.txt, on the FS-1) the Measure page is Align Sample and
    /// Measure: no recipes or scans, no camera, no stage moves (those hide on <see cref="HasStage"/>).
    /// </summary>
    public bool StageSystem => _shared.IsConnected && _api.ControlSettled ? HasStage : MapSettings.Current.LastHadStage ?? true;

    /// <summary>The Measure button's tooltip: with a stage, the Z auto-align runs first; without, the alignment view opens.</summary>
    public string MeasureToolTip => StageSystem
        ? "Z align, then measure the recipe"
        : "Align the sample (the alignment view opens), then measure it";

    private bool? _stageSystemShown;
    private bool _autoRecipe;   // the recipe is being switched for the instrument, not chosen: not remembered

    private void RefreshStageSystem()
    {
        if (_shared.IsConnected && _api.ControlSettled && MapSettings.Current.LastHadStage != HasStage)
            MapSettings.Current.LastHadStage = HasStage;
        bool stage = StageSystem;
        if (_stageSystemShown == stage) return;
        _stageSystemShown = stage;
        OnPropertyChanged(nameof(StageSystem));
        OnPropertyChanged(nameof(ShowPanelCamera));
        OnPropertyChanged(nameof(MeasureToolTip));
        // Without a stage only Single Point can run, and the recipe list is hidden; with one, the recipe last chosen.
        var remembered = Recipes.FirstOrDefault(r => r.Id == MapSettings.Current.RecipeId);
        var want = !stage ? SinglePoint : remembered ?? SelectedRecipe;
        if (want is null || want == SelectedRecipe) return;
        _autoRecipe = true;
        try { SelectedRecipe = want; }
        finally { _autoRecipe = false; }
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
        // Another instrument may have another camera; and a connect's instrument info (stage, serial) comes after it opens.
        var info = _shared.IsConnected ? _api.Api2Info : null;
        if (_shared.IsConnected != _wasConnected || !ReferenceEquals(info, _cameraForInfo))
        {
            _wasConnected = _shared.IsConnected;
            _cameraForInfo = info;
            _stageRefused = false;   // another connection: its stage answers for itself
            _ = ReloadCameraAsync();
        }
        OnPropertyChanged(nameof(HasStage));
        OnPropertyChanged(nameof(ShowNoStage));
        OnPropertyChanged(nameof(NoStageText));
        RefreshStageSystem();
        UpdateStageTimer();
        NotifyCanExecuteChanged();
    }

    public void NotifyCanExecuteChanged()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        LoadPositionCommand.NotifyCanExecuteChanged();
        LoadOrCenterCommand.NotifyCanExecuteChanged();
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
        if (value is not null && !_autoRecipe) MapSettings.Current.RecipeId = value.Id;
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
        : SelectedRecipe is { } r ? r.Summary(PointsOf(r).Count)
        : string.Empty;

    /// <summary>The scan's full description, behind the info icon (none for Single Point).</summary>
    public string ScanDetails => SelectedRecipe is { IsSinglePoint: false } r ? r.Details(PointsOf(r).Count) : string.Empty;

    private (MapRecipe Recipe, List<MapPatternPoint> Points)? _points;

    /// <summary>
    /// A named recipe's points, solved once: a large grid set by its point count takes a moment, and the scan lines
    /// and <see cref="ReachWarning"/> (raised with every stage reading) all need them. A saved recipe is replaced on
    /// an edit (the editor works on a copy), never changed in place, so its object stands for its points.
    /// </summary>
    private List<MapPatternPoint> PointsOf(MapRecipe r)
    {
        if (_points is { } c && ReferenceEquals(c.Recipe, r)) return c.Points;
        var pts = ScanPatternGenerator.Generate(r);
        _points = (r, pts);
        return pts;
    }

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
            var pts = PointsOf(r);
            var (ox, oy) = MapScanRunner.Origin(r, pts, st);
            // An R-θ stage checks a move itself, after pre-align offsets it doesn't report: counted here by its radius alone.
            bool Far(double x, double y) => st.Type == FsStageType.RTheta ? Math.Sqrt(x * x + y * y) > st.XMax + 1e-6 : !st.Reaches(x, y);
            int far = pts.Count(q => Far(q.X + ox, q.Y + oy));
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

    /// <summary>Writes the recipe's file; a failure is said in the page's status line (the recipe still works until FS Studio closes).</summary>
    private void TrySave(MapRecipe r)
    {
        try { MapRecipeStore.Save(r); }
        catch (Exception ex)
        {
            AppLog.Error($"Saving map recipe '{r.Name}' failed", ex);
            Status = $"The recipe \"{r.Name}\" could not be saved: {ex.Message}";
        }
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
    /// <summary>A new recipe: saves a camera image at each point, shown when that point is selected on the map.</summary>
    public MapRecipe NewRecipe() => new() { Name = UniqueName("New recipe"), AcquisitionTime = SinglePoint.AcquisitionTime, SaveImages = true };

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
    [NotifyPropertyChangedFor(nameof(StageText), nameof(HasStage), nameof(ReachWarning), nameof(LoadButtonText))]
    private FsStageState? _stage;

    /// <summary>The button beside Align Sample: "Move to Center" with the sample at the load position, otherwise "Load Sample".</summary>
    public string LoadButtonText => Stage?.AtLoad == true ? "Move to Center" : "Load Sample";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(LoadPositionCommand), nameof(LoadOrCenterCommand), nameof(CenterCommand), nameof(MoveToCommand),
        nameof(AlignZCommand), nameof(HomeXYCommand), nameof(HomeZCommand), nameof(JogCommand),
        nameof(MoveZCommand), nameof(SamplePositionCommand), nameof(JogZCommand))]
    private bool _stageBusy;

    /// <summary>The connected instrument has the FS-API stage commands (firmware 9.02 with a mapping stage), and hasn't
    /// refused one as unsupported on this connection (<see cref="NoteStageStatusAsync"/>).</summary>
    public bool HasStage => _shared.IsConnected && _api.Api2Info?.SupportsStage == true && !_stageRefused;

    /// <summary>A stage command was answered NotSupported on this connection: see <see cref="NoteStageStatusAsync"/>.</summary>
    private bool _stageRefused;

    /// <summary>
    /// 9.x firmware can list a mapping stage it can't drive ('Disable Mapping Stage' set, or a manual stage); it then
    /// answers every stage command NotSupported. From that answer on, this connection counts as having no stage: no
    /// polls, jogs (cmd 43) or Z aligns, and the page shows itself without one.
    /// </summary>
    private async Task NoteStageStatusAsync(FsApiStatus status)
    {
        if (status != FsApiStatus.NotSupported || _stageRefused) return;
        _stageRefused = true;
        AppLog.Warn("The instrument refused a stage command as not supported: treated as having no mapping stage until it reconnects.");
        // Single measurements clear the instrument's scan pattern only while there is a stage (with one selected, a manual
        // stage's cmd 13 runs the instrument's own scan): cleared here, before the stage goes.
        await _api.SetScanPatternAsync(0);
        Stage = null;
        OnInstrumentStateChanged();
        _ = ReloadCameraAsync();   // the camera belongs to the stage
    }

    /// <summary>A map recipe without a stage to run it (Single Point needs none). Not while a connect's handshake is still
    /// reading what the instrument has.</summary>
    public bool ShowNoStage => !HasStage && SelectedRecipe is { IsSinglePoint: false } && (!_shared.IsConnected || _api.ControlSettled);

    public string NoStageText => !_shared.IsConnected
        ? "Connect to an instrument with a mapping stage."
        : _stageRefused
        ? "This recipe needs a mapping stage, and this instrument's stage can't be driven (it is disabled or manual). Single Point measures without one."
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

    /// <summary>Reads the stage now (Motor Movement opening), unless something has the instrument.</summary>
    public Task RefreshStageAsync() => PollStageAsync();

    private async Task PollStageAsync()
    {
        // GetStage would stop live alignment, and the instrument answers busy while it measures or moves.
        if (_stagePollInFlight || StageBusy || IsRunning || _shared.IsBusy || _shared.IsAligning || _shared.Dynamic.IsRunning || !HasStage) return;
        _stagePollInFlight = true;
        try
        {
            var r = await _api.GetStageResultAsync();
            if (r.Value is { } st) Stage = st;
            await NoteStageStatusAsync(r.Status);   // a stage it can't drive: no more polls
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
            await NoteStageStatusAsync(r.Status);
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
        await NoteStageStatusAsync(r.Status);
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

    /// <summary>Load Sample, or Move to Center when the sample is at the load position (read fresh: the stage may have been moved elsewhere).</summary>
    [RelayCommand(CanExecute = nameof(CanUseStage))]
    private async Task LoadOrCenterAsync()
    {
        if (await SafeGetStageAsync() is { } st) Stage = st;
        await (Stage?.AtLoad == true ? CenterAsync() : LoadPositionAsync());
    }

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
        await NoteStageStatusAsync(r.Status);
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

    /// <summary>The Map panel's own preview (live, or a map point's picture): hidden while the large view has it (one view at a
    /// time), and on an instrument without a mapping stage (those have no camera).</summary>
    public bool ShowPanelCamera => StageSystem && (HasCameraPreview || PointImage is not null) && !CameraInGraphs;

    // ---------------- A map point's picture in the camera views ----------------

    /// <summary>
    /// The selected map point's camera picture (a map measured with images, now or reopened), shown in the camera views
    /// in place of the live image; null = live. Clicks on it don't move the stage; Live view goes back.
    /// </summary>
    public CameraStill? PointImage { get; private set; }

    /// <summary>"Point 7  ·  X 12.5  Y -30.0 mm", the label on <see cref="PointImage"/>.</summary>
    public string PointImageLabel { get; private set; } = string.Empty;

    public bool ShowingPointImage => PointImage is not null;

    private string? _pointImagePath;
    private string? _liveForPath;   // Live view pressed on this picture: it stays live until another point is selected
    private int _pointImageSerial;

    private async Task UpdatePointImageAsync()
    {
        int serial = ++_pointImageSerial;
        var map = _session.CurrentMap;
        var sel = _session.SelectedMapPoints;
        // While a map runs, the views show each point's picture as it is measured instead.
        var img = !IsRunning && map is not null && sel.Count == 1 ? MapPointImages.Find(map, sel[0]) : null;
        if (img is not { } found) { SetPointImage(null, null, string.Empty); return; }
        if (found.Path != _liveForPath) _liveForPath = null;
        if (found.Path == _liveForPath) { SetPointImage(null, null, string.Empty); return; }
        if (found.Path == _pointImagePath) return;
        var still = await CameraService.LoadStillAsync(found.Path);
        if (serial != _pointImageSerial) return;   // another point selected meanwhile
        var p = map!.Points[sel[0]];
        SetPointImage(still, still is null ? null : found.Path, $"Point {found.Number}  ·  X {p.X:0.0}  Y {p.Y:0.0} mm");
    }

    private void SetPointImage(CameraStill? still, string? path, string label)
    {
        if (PointImage is null && still is null) return;
        PointImage = still;
        _pointImagePath = path;
        PointImageLabel = label;
        OnPropertyChanged(nameof(ShowingPointImage));
        OnPropertyChanged(nameof(ShowPanelCamera));
        CameraChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Back to the live camera image from a map point's picture.</summary>
    [RelayCommand]
    private void ShowLiveCamera()
    {
        _liveForPath = _pointImagePath;
        SetPointImage(null, null, string.Empty);
    }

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
        // The camera belongs to the mapping stage: an instrument without one has no camera.
        if (_isActive && HasStage && Calibration is { CameraId.Length: > 0 } c) await CameraService.Current.OpenAsync(c.CameraId);
        else if (!IsRunning) await CameraService.Current.CloseAsync();
        CameraChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A click on the camera image: the stage brings that spot under the beam.</summary>
    public async Task MoveToImagePointAsync(double u, double v)
    {
        if (ShowingPointImage || IsRunning) return;   // a stored picture: its spots aren't where the stage is now
        if (Calibration is { HasStage: false })
        {
            // Said in the Instrument panel's status line, only when someone tries it.
            _shared.StatusNote = "To move by clicking the image, calibrate the stage to the camera (Camera Calibration).";
            return;
        }
        if (Calibration is not { } cal || !CanUseStage()) return;
        StageBusy = true;   // before the first await: a second click (a double click) must not start a second move
        try
        {
            var st = await SafeGetStageAsync();
            if (st is null) { Status = "The stage position could not be read."; return; }
            // The click's offset from the beam, through the calibration, is the sample point to bring under the beam;
            // an R-θ stage gets there by the R and θ move said here, with a Z align after it so the beam mark is true on
            // a sample that isn't flat. Then the camera checks and corrects with small moves (CameraStageServo).
            var (x, y) = cal.SampleAt(st.X, st.Y, u, v);
            if (!st.Reaches(x, y)) { Status = "That spot is beyond the stage's reach."; return; }
            string how = st.Type == FsStageType.RTheta ? CameraCalibration.RThetaMoveText(st.X, st.Y, x, y) : $"to ({x:0.00}, {y:0.00}) mm";
            Status = $"Moving {how}…";
            StageMoveStarted?.Invoke(this, EventArgs.Empty);
            await _shared.StopAlignmentIfActiveAsync();
            var mover = new ClickMover(_api, CameraService.Current.IsOpen);
            var o = await CameraStageServo.CenterAsync(mover, cal, st.X, st.Y, u, v, CancellationToken.None);
            Stage = await SafeGetStageAsync() ?? Stage;
            // An R-θ stage checks its reach itself (with its pre-align offsets): it refuses a spot beyond it as BadArgument.
            Status = o is null ? (mover.LastStatus == FsApiStatus.BadArgument ? "That spot is beyond the stage's reach." : "The stage did not move.")
                : o.Note is { } note ? note
                : o.Corrections > 0 ? $"On the beam within {o.ErrorPx:0.0} pixels, after {o.Corrections} correction{(o.Corrections == 1 ? "" : "s")} by the camera."
                : string.Empty;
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
    /// A Z align after a camera-guided move. When it fails (no signal, as on paper or a matte sample), Z goes back to
    /// where it was: a failed align can leave the sample anywhere in its search, and with a camera that looks at an
    /// angle a height change also shifts the image. The outcome goes to the app's log.
    /// </summary>
    public static async Task AlignZOrRestoreAsync(IFsApiService api, FsStageState before, string who)
    {
        try
        {
            var a = await api.StageAutoAlignAsync(fromNominal: false);
            if (a.Ok && a.Value is { Aligned: true } ok)
            {
                AppLog.Info($"{who}: Z aligned at ({before.X:0.000}, {before.Y:0.000}) mm, Z {before.Z:0.000} → {ok.Stage?.Z ?? float.NaN:0.000} mm.");
                return;
            }
            AppLog.Info($"{who}: Z align failed at ({before.X:0.000}, {before.Y:0.000}) mm (result {a.Value?.Result.ToString() ?? a.Status.ToString()}); Z back to {before.Z:0.000} mm.");
            await api.StageMoveZAsync(before.Z);
        }
        catch (Exception ex)
        {
            AppLog.Error($"{who}: Z align", ex);
        }
    }

    /// <summary>Click-to-move's stage and camera: the move to the clicked spot is followed by a Z align (no signal there: none).</summary>
    private sealed class ClickMover : ICameraStageMover
    {
        private readonly IFsApiService _api;
        private readonly bool _camera;

        public ClickMover(IFsApiService api, bool camera) { _api = api; _camera = camera; }

        /// <summary>The instrument's answer to the last move.</summary>
        public FsApiStatus LastStatus { get; private set; } = FsApiStatus.Ok;

        public async Task<(double X, double Y)?> MoveToAsync(double x, double y, bool alignZ, CancellationToken ct)
        {
            var r = await _api.StageMoveToAsync((float)x, (float)y);
            LastStatus = r.Status;
            if (!r.Ok || r.Value is not { } s) return null;
            if (alignZ) await AlignZOrRestoreAsync(_api, s, "Click-to-move");
            return (s.X, s.Y);
        }

        public async Task<GrayFrame?> GrabAsync(CancellationToken ct)
        {
            if (!_camera) return null;
            await Task.Delay(250, ct);   // let the image settle after the move
            return await CameraService.Current.GrabGrayAsync(3, ct, average: 4);
        }
    }

    // ---------------- Run ----------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(LoadPositionCommand), nameof(LoadOrCenterCommand), nameof(CenterCommand),
        nameof(MoveToCommand), nameof(AlignZCommand), nameof(HomeXYCommand), nameof(HomeZCommand), nameof(JogCommand),
        nameof(MoveZCommand), nameof(SamplePositionCommand), nameof(JogZCommand))]
    [NotifyPropertyChangedFor(nameof(ShowCancel), nameof(CancelText), nameof(CancelToolTip))]
    private bool _isRunning;

    /// <summary>Single Point's Mueller matrix measurement is under way: Cancel takes Measure's place, as for a map.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyPropertyChangedFor(nameof(ShowCancel), nameof(CancelText), nameof(CancelToolTip))]
    private bool _isMuellerRunning;

    private CancellationTokenSource? _muellerCts;

    public bool ShowCancel => IsRunning || IsMuellerRunning;
    public string CancelText => IsMuellerRunning ? "Cancel" : "Cancel map";
    public string CancelToolTip => IsMuellerRunning
        ? "Stop the Mueller matrix measurement (nothing is kept)"
        : "End the map after the current step; the points measured so far are kept in the measurement history";

    // While a map runs the camera views show the live image, labeled with the run's step, so moving and standing still
    // both show (user, 2026-11-22: it replaced a fixed picture of each point).
    partial void OnIsRunningChanged(bool value)
    {
        if (value) SetPointImage(null, null, string.Empty);   // a selected point's picture gives way to the live image
        CameraChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>While a map runs: "Point 7 of 49  ·  Moving", the label on the live camera image; empty otherwise.</summary>
    [ObservableProperty]
    private string _runStep = string.Empty;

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

    private bool CanStop() => IsRunning || IsMuellerRunning;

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
            if (_shared.IsMuellerMeasurement)
            {
                // The matrix shows on the Graphs panel's Mueller tab; a reflection measurement's N, C, S are also the measured
                // data, fit with the recipe's model when it has one (loaded once the last data has left the screen, as Single
                // Point does). Straight-through there is no sample surface to align on; reflection aligns as Single Point does.
                if (!_shared.StraightThrough && !await ChooseSinglePointPlaceAsync()) return;
                _muellerCts = new CancellationTokenSource();
                IsMuellerRunning = true;
                try
                {
                    bool straight = _shared.StraightThrough;
                    await _shared.Single.MeasureMuellerAsync(_shared.AcquisitionTimeSeconds, straight,
                        _shared.MeasurementLogDetail(), _muellerCts.Token,
                        afterClear: () => { if (!straight && recipe.ModelJson is { Length: > 0 } model) LoadModelIntoAnalysis(model); });
                }
                finally
                {
                    IsMuellerRunning = false;
                    _muellerCts.Dispose();
                    _muellerCts = null;
                }
                if (!_shared.StraightThrough) Stage = await SafeGetStageAsync() ?? Stage;
                return;
            }
            if (!await ChooseSinglePointPlaceAsync()) return;
            // Simulation makes the measurement from a model: with none at all, stop before aligning or clearing anything.
            if (AppServices.Instrument.UseSimulation && recipe.ModelJson is not { Length: > 0 } && (_session.Model?.Layers.Count ?? 0) == 0)
            {
                Status = "Simulation makes the measurement from the Analysis model: load or build one first.";
                return;
            }
            // Align first: Cancel, or a stage that can't align, keeps the last measurement on screen.
            if (!await _shared.EnsureAlignedAsync("Measure")) return;
            // The last measurement leaves the screen now. Before the recipe's model: leaving multi-sample mode fixes the
            // shared parameters of the model that was fit, not the recipe's.
            _session.ClearForNewMeasurement();
            await _session.WhenDataLoadedAsync();   // after a running fit has stopped: the model isn't loaded under it
            if (recipe.ModelJson is { Length: > 0 } model) LoadModelIntoAnalysis(model);
            await _shared.Single.MeasureWithAsync(_shared.AcquisitionTimeSeconds, _shared.HighAccuracy, _shared.MeasurementLogDetail, aligned: true);
            Stage = await SafeGetStageAsync() ?? Stage;
            return;
        }
        if (recipe.MeasurementType != MapMeasurementType.Ellipsometry)
        {
            Status = "Transmission intensity measurements aren't available from the instrument yet: set the recipe's measurement to Ellipsometry.";
            return;
        }
        bool simulate = AppServices.Instrument.UseSimulation;
        const string needsModel = "Simulation makes each point's data from the Analysis model: load or build one first.";
        if (simulate && recipe.ModelJson is not { Length: > 0 } && (_session.Model?.Layers.Count ?? 0) == 0)
        {
            Status = needsModel;   // checked before anything leaves the screen
            return;
        }
        _session.ClearForNewMeasurement();   // now, and before the recipe's model (as for Single Point)
        await _session.WhenDataLoadedAsync();   // after a running fit has stopped: the model isn't loaded under it
        if (recipe.ModelJson is { Length: > 0 } json) LoadModelIntoAnalysis(json);
        if (simulate && (_session.Model?.Layers.Count ?? 0) == 0)
        {
            Status = needsModel;   // the recipe's model didn't load
            return;
        }
        bool images = recipe.SaveImages && CameraService.Current.IsOpen;
        int? none = _shared.Models.FirstOrDefault(m => m.Name.Contains("none", StringComparison.OrdinalIgnoreCase))?.Index;

        RunStep = "Starting…";
        IsRunning = true;
        _shared.IsBusy = true;
        Status = recipe.SaveImages && !images ? "No camera is open: the map runs without images." : string.Empty;
        SkippedText = string.Empty;
        ProgressText = "Starting…";
        var run = _runCts = new CancellationTokenSource();
        MapRunResult result;
        try
        {
            await _shared.StopAlignmentIfActiveAsync();
            var progress = new Progress<MapRunProgress>(p =>
            {
                // Posted, so one can arrive after the run has ended: the end's lines stay.
                if (_runCts != run) return;
                ProgressText = p.Index >= p.Count
                    ? p.Step
                    : $"Point {p.Index + 1} / {p.Count}  ({p.X:0.0}, {p.Y:0.0})  ·  {p.Step}" +
                      (p.Remaining is { } r ? $"  ·  about {MapScanRunner.Duration(r)} left" : "");
                RunStep = p.Index >= p.Count ? p.Step : $"Point {p.Index + 1} of {p.Count}  ·  {p.Step}";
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
            RunStep = string.Empty;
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
        await NoteStageStatusAsync(result.StageStatus);   // a stage it can't drive: the page shows the instrument without one
        if (HasStage) Stage = await SafeGetStageAsync() ?? Stage;

        // Keep the map (a stopped one too) in the measurement history, with its camera images.
        MeasurementLogEntry? logged = null;
        if (result.Map is { Points.Count: > 0 } map)
        {
            string detail = $"{recipe.Name}  ·  {map.Points.Count} points  ·  {recipe.MeasurementSummary()}" + (simulate ? "  ·  Simulation" : "");
            logged = _shared.LogMeasurement(Encoding.UTF8.GetBytes(DataWriter.WriteMap(map)), "Map", detail, result.ImagesFolder);
            // The pictures moved from staging into the history entry: the map in Analysis follows them.
            if (result.ImagesFolder is not null) map.ImagesFolder = logged is null ? null : MeasurementLog.ImagesFolder(logged);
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
        if (IsMuellerRunning)
        {
            _muellerCts?.Cancel();
            return;
        }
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
}

/// <summary>Where Single Point measures when the stage is off the center.</summary>
public enum SinglePointPlace
{
    Cancel,
    Here,
    Center,
}
