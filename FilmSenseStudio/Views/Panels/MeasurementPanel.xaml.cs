using System;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace FilmSenseStudio.Views.Panels;

public sealed partial class MeasurementPanel : UserControl
{
    private MeasurementViewModel? _vm;

    public MeasurementPanel()
    {
        InitializeComponent();
        UpdateModeButtons(MeasurementPanelMode.Map);
        DataContextChanged += OnDataContextChanged;
        ShiftWheel.Attach(MoveABox, MoveBBox, MoveZBox);
        Loaded += (_, _) => UpdatePanelShown();
        Unloaded += (_, _) => _vm?.Map.SetPanelShown(false);
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdatePanelShown());
    }

    /// <summary>Shown = loaded and not folded away (the Dashboard collapses the panel on a narrow window), or with its camera
    /// in the graph window (Large view, which a fold must not close): only then is the camera kept open and the stage polled.</summary>
    private void UpdatePanelShown()
    {
        if (_vm?.Map is { } map) map.SetPanelShown(IsLoaded && (Visibility == Visibility.Visible || map.CameraInGraphs));
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_vm is not null)
        {
            _vm.AlignmentRequested = null;
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.Log.SaveRequested -= OnSaveDataRequestedAsync;
            _vm.Log.ActiveSelectionNeeded -= OnActiveSelectionNeeded;
            _vm.NameMeasurementRequested = null;
            _vm.Map.CameraChanged -= OnCameraChanged;
            _vm.Map.PropertyChanged -= OnMapPropertyChanged;
            _vm.Map.PlaceRequested = null;
            _vm.Map.SetPanelShown(false);
        }

        _vm = DataContext as MeasurementViewModel;
        if (_vm is { } vm)
        {
            vm.AlignmentRequested = AlignBeforeMeasureAsync;
            vm.PropertyChanged += OnVmPropertyChanged;
            UpdateHardwareStatusColor();
            UpdateModeButtons(vm.SelectedPanelMode);
            vm.Log.SaveRequested += OnSaveDataRequestedAsync;
            vm.Log.ActiveSelectionNeeded += OnActiveSelectionNeeded;
            vm.NameMeasurementRequested = entry => RenameAsync(new MeasurementLogItem(entry), isNew: true);
            vm.Map.CameraChanged += OnCameraChanged;
            vm.Map.PropertyChanged += OnMapPropertyChanged;
            UpdateStageSignalRow();
            vm.Map.PlaceRequested = AskSinglePointPlaceAsync;
            OnCameraChanged(null, EventArgs.Empty);
            if (IsLoaded) UpdatePanelShown();
        }
    }

    /// <summary>Without a stage there is no Load Sample (Align Sample takes its row) and no Motor Movement line.</summary>
    private void UpdateStageSignalRow()
    {
        bool stage = _vm?.Map.HasStage == true;
        Grid.SetColumnSpan(AlignSampleButton, stage ? 1 : 2);
        StageSignalRow.Visibility = stage ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMapPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MapMeasurementViewModel.HasStage)) UpdateStageSignalRow();
        // The Large view closed while the panel is folded: nothing shows the camera now.
        else if (e.PropertyName == nameof(MapMeasurementViewModel.CameraInGraphs) && IsLoaded) UpdatePanelShown();
        // Only the label: re-attaching the stream at every step would flash the image.
        else if (e.PropertyName == nameof(MapMeasurementViewModel.RunStep)
                 && !_cameraDialogOpen && _vm?.Map is { CameraInGraphs: false, PointImage: null } map)
            MapCamera.Label = map.RunStep;
    }

    // ---- Map mode -----------------------------------------------------------------------------------

    private bool _cameraDialogOpen;   // its own view shows the stream meanwhile (one view at a time)

    private void OnCameraChanged(object? sender, EventArgs e)
    {
        // The calibration dialog or the large view in the graph window has the stream meanwhile.
        if (_cameraDialogOpen || _vm?.Map.CameraInGraphs == true) return;
        if (_vm?.Map is { PointImage: { } still } m) MapCamera.ShowStill(still, m.PointImageLabel);   // the selected point's
        else
        {
            MapCamera.AttachPlayer();
            MapCamera.Label = _vm?.Map.RunStep;   // a map run's step; empty otherwise
        }
        MapCamera.Beam = Controls.CameraView.BeamOf(_vm?.Map.Calibration);
    }

    private async void MapCamera_ImageClicked(object? sender, (double U, double V) p)
    {
        try
        {
            if (_vm is not null) await _vm.Map.MoveToImagePointAsync(p.U, p.V);
        }
        catch (Exception ex) { Services.AppLog.Error("Moving to a clicked camera point failed", ex); }
    }

    /// <summary>Why Camera or System Calibration can't open now (they drive the stage and the instrument), or null.</summary>
    private static string? CalibrationBlockedText(MeasurementViewModel vm) =>
        !vm.IsConnected ? "The instrument isn't connected."
        : !vm.Api.ControlSettled ? "Still connecting to the instrument; try again in a moment."
        : !vm.CanCalibrate ? "Wait until the measurement or stage move has finished."
        : null;

    private async void CameraCalibration_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_vm is null || XamlRoot is null) return;
            var map = _vm.Map;
            string title = map.HasCamera ? "Camera Calibration" : "Camera Setup";   // as the button says
            // Its stage moves and its camera choice would land in a map run or a measurement under way.
            if (CalibrationBlockedText(_vm) is { } blocked)
            {
                await ShowMessageAsync(title, blocked);
                return;
            }
            await _vm.StopAlignmentIfActiveAsync();
            var dialog = new Dialogs.CameraCalibrationDialog(_vm.Api, map.InstrumentKey, map.Calibration)
            {
                XamlRoot = XamlRoot,
                Title = title,
            };
            _cameraDialogOpen = true;
            try { await dialog.ShowAsync(); }
            finally { _cameraDialogOpen = false; }
            await map.ReloadCameraAsync();   // saved or not: back to this instrument's calibration and camera
            OnCameraChanged(null, EventArgs.Empty);
        }
        catch (Exception ex) { Services.AppLog.Error("Camera Calibration dialog failed", ex); }
    }

    private Task ShowMessageAsync(string title, string text) => XamlRoot is null ? Task.CompletedTask
        : new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
            CloseButtonText = "OK",
            XamlRoot = XamlRoot,
        }.ShowAsync().AsTask();

    // ---- Recipe list: "+ New Recipe", Single Point, a line, the saved recipes ----------------------------------

    /// <summary>The Recipe list is as wide as its button, like a drop-down list.</summary>
    private void MapRecipeButton_SizeChanged(object sender, SizeChangedEventArgs e) =>
        MapRecipeMenu.MenuFlyoutPresenterStyle = new Style(typeof(MenuFlyoutPresenter))
        {
            Setters = { new Setter(FrameworkElement.MinWidthProperty, e.NewSize.Width) },
        };

    /// <summary>Builds the Recipe list as it opens (downward), the current recipe checked.</summary>
    private void MapRecipeMenu_Opening(object sender, object e)
    {
        if (_vm is null) return;
        var map = _vm.Map;
        MapRecipeMenu.Items.Clear();

        var add = new MenuFlyoutItem { Text = "+ New Recipe" };
        add.Click += async (_, _) => await NewRecipeAsync();
        MapRecipeMenu.Items.Add(add);

        bool line = false;
        foreach (var r in map.Recipes)
        {
            if (!r.IsBuiltIn && !line)
            {
                MapRecipeMenu.Items.Add(new MenuFlyoutSeparator());
                line = true;
            }
            var item = new RadioMenuFlyoutItem { Text = r.Name, GroupName = "MapRecipe", IsChecked = ReferenceEquals(r, map.SelectedRecipe) };
            item.Click += (_, _) => map.SelectedRecipe = r;
            MapRecipeMenu.Items.Add(item);
        }
    }

    /// <summary>Opens the recipe editor; null when cancelled.</summary>
    private async Task<Dialogs.MapRecipeDialog?> EditRecipeAsync(Analysis.Mapping.MapRecipe recipe, bool saved, string title)
    {
        if (_vm is null || XamlRoot is null) return null;
        var map = _vm.Map;
        Func<Task<(double X, double Y)?>>? position = map.HasStage
            ? async () => await _vm.Api.GetStageAsync() is { } s ? (s.X, s.Y) : null
            : null;
        var dialog = new Dialogs.MapRecipeDialog(recipe, saved, Services.MapSettings.Current.SecondsPerPoint, position)
        {
            XamlRoot = XamlRoot,
            Title = title,
        };
        await dialog.ShowAsync();
        return dialog.Outcome == Dialogs.MapRecipeOutcome.Cancel ? null : dialog;
    }

    private async Task NewRecipeAsync()
    {
        try
        {
            if (_vm is null) return;
            if (await EditRecipeAsync(_vm.Map.NewRecipe(), saved: false, "New mapping recipe") is { Outcome: Dialogs.MapRecipeOutcome.Save } d)
                _vm.Map.SaveRecipe(d.Recipe);
        }
        catch (Exception ex) { Services.AppLog.Error("Creating a map recipe failed", ex); }
    }

    /// <summary>The saved recipe's editor: Save, Save as new (a copy under its own name), or Delete (confirmed here).</summary>
    private async void MapRecipeEdit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_vm?.Map.SelectedRecipe is not { IsBuiltIn: false } r) return;
            var d = await EditRecipeAsync(r, saved: true, "Mapping recipe");
            switch (d?.Outcome)
            {
                case Dialogs.MapRecipeOutcome.Save:
                    _vm.Map.SaveRecipe(d.Recipe);
                    break;
                case Dialogs.MapRecipeOutcome.SaveAsNew:
                    var copy = d.Recipe.Clone();   // a new Id: the original stays as it was
                    copy.Name = _vm.Map.UniqueName(string.Equals(copy.Name, r.Name, StringComparison.CurrentCultureIgnoreCase) ? $"Copy of {r.Name}" : copy.Name);
                    _vm.Map.SaveRecipe(copy);
                    break;
                case Dialogs.MapRecipeOutcome.Delete:
                    if (XamlRoot is null) return;
                    var confirm = new ContentDialog
                    {
                        Title = "Delete mapping recipe",
                        Content = $"Delete \"{r.Name}\"? Maps already measured with it are not affected.",
                        PrimaryButtonText = "Delete",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = XamlRoot,
                    };
                    if (await confirm.ShowAsync() == ContentDialogResult.Primary) _vm.Map.DeleteRecipe(r);
                    break;
            }
        }
        catch (Exception ex) { Services.AppLog.Error("Editing a map recipe failed", ex); }
    }

    private static IntPtr MainHwnd() => App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    /// <summary>Single Point with the stage off the center: measure where it is, or move to the center first.</summary>
    private async Task<SinglePointPlace> AskSinglePointPlaceAsync(string where)
    {
        if (XamlRoot is null) return SinglePointPlace.Here;
        var dialog = new ContentDialog
        {
            Title = "Single Point",
            Content = new TextBlock
            {
                Text = $"The stage isn't at the center. Measure where it is, at {where}, or move to the center first?",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420,
            },
            PrimaryButtonText = "Measure here",
            SecondaryButtonText = "Move to center",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() switch
        {
            ContentDialogResult.Primary => SinglePointPlace.Here,
            ContentDialogResult.Secondary => SinglePointPlace.Center,
            _ => SinglePointPlace.Cancel,
        };
    }

    private void MapModelMenu_Opening(object sender, object e)
    {
        if (MapModelPrebuilt.Items.Count > 0) return;
        foreach (string name in Analysis.PrebuiltModels.Names)
        {
            var item = new MenuFlyoutItem { Text = name };
            item.Click += (_, _) =>
            {
                try { _vm?.Map.UseModel(Analysis.PrebuiltModels.Build(name), name); }
                catch (Exception ex) { _ = ShowMessageAsync("Prebuilt model", ex.Message); }
            };
            MapModelPrebuilt.Items.Add(item);
        }
    }

    private void MapModelAnalysis_Click(object sender, RoutedEventArgs e) => _vm?.Map.UseAnalysisModel();

    private void MapModelNone_Click(object sender, RoutedEventArgs e) => _vm?.Map.ClearModel();

    private async void MapModelFile_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string? path = FilmSenseStudio.Tutorial.NativeOpenFileDialog.PickFiles(MainHwnd(), start, "Open Model", ".mod", ".json", ".txt").FirstOrDefault();
        if (path is null) return;
        try
        {
            Services.LastFolder.Note(path);
            var model = Analysis.FsModelFile.IsFsModel(path)
                ? Analysis.FsModelImporter.Import(path, Analysis.MaterialLibrary.SearchFolders).Model
                : Analysis.AnalysisSession.ModelFromJson(System.IO.File.ReadAllText(path));
            _vm.Map.UseModel(model, System.IO.Path.GetFileNameWithoutExtension(path));
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Open model", $"The model could not be opened: {ex.Message}");
        }
    }

    private bool _motorOpen;           // Motor Movement is open
    private bool _motorSignalWanted;   // it has asked for the live signal (until it closes)

    /// <summary>Motor Movement: the boxes start at where the stage is now (outside Map mode it isn't polled); the live
    /// signal's numbers show at the top while it is open.</summary>
    private async void MotorFlyout_Opening(object sender, object e)
    {
        try
        {
            _motorOpen = true;
            if (_vm is null) return;
            MotorNumbers.DataContext = _vm;
            await _vm.Map.RefreshStageAsync();   // before live alignment starts (a stage read would stop it)
            _vm.Map.PrefillMoveTo();
            if (_motorOpen && !_motorSignalWanted)   // still open after the stage read
            {
                _motorSignalWanted = true;
                _vm.WantLiveSignal(true);
            }
        }
        catch (Exception ex) { Services.AppLog.Error("Reading the stage for Motor Movement failed", ex); }
    }

    private bool _signalWanted;   // the Signal Display has asked for the live signal (until it closes)

    /// <summary>
    /// The Signal Display (beside Measure, and in the Real Time controls; each has its own copy): live alignment runs
    /// while it is open (its shapes and numbers are live).
    /// </summary>
    private void SignalFlyout_Opening(object sender, object e)
    {
        if (_vm is null) return;
        if (SignalPanelOf(sender) is { } panel) panel.DataContext = _vm;
        if (_signalWanted) return;
        _signalWanted = true;
        _vm.WantLiveSignal(true);
    }

    /// <summary>The Signal Display panel inside the flyout that is opening or closing.</summary>
    private static SignalDisplayPanel? SignalPanelOf(object? flyout) =>
        (flyout as Flyout)?.Content is Panel p ? p.Children.OfType<SignalDisplayPanel>().FirstOrDefault() : null;

    private void SignalFlyout_Closed(object? sender, object e)
    {
        if (SignalPanelOf(sender) is { } panel) panel.DataContext = null;   // closed: it stops drawing
        if (!_signalWanted) return;
        _signalWanted = false;
        _vm?.WantLiveSignal(false);
    }

    private void MotorFlyout_Closed(object? sender, object e)
    {
        _motorOpen = false;
        if (!_motorSignalWanted) return;
        _motorSignalWanted = false;
        _vm?.WantLiveSignal(false);
    }

    /// <summary>The X in the corner of the Signal Display (either copy) and of Motor Movement: it closes the one that
    /// is open. A click outside it or Esc closes it too; every way, its Closed handler above stops the live signal.</summary>
    private void FlyoutClose_Click(object sender, RoutedEventArgs e)
    {
        SignalFlyout.Hide();
        RealTimeSignalFlyout.Hide();
        MotorFlyout.Hide();
    }

    private void MoveToGo_Click(object sender, RoutedEventArgs e)
    {
        // A typed value reaches the binding only on Enter or focus loss.
        NumberBoxCommit.Commit(MoveABox);
        NumberBoxCommit.Commit(MoveBBox);
        if (_vm?.Map.MoveToCommand is { } cmd && cmd.CanExecute(null)) cmd.Execute(null);
    }

    private void MoveZGo_Click(object sender, RoutedEventArgs e)
    {
        NumberBoxCommit.Commit(MoveZBox);
        if (_vm?.Map.MoveZCommand is { } cmd && cmd.CanExecute(null)) cmd.Execute(null);
    }

    // Enter in a Move to box moves the stage, as Go does (handled before the box's own Enter, which only commits).
    private void MoveXYBox_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        MoveToGo_Click(sender, e);
    }

    private void MoveZBox_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        MoveZGo_Click(sender, e);
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MeasurementViewModel.HardwareStatusIsError)) UpdateHardwareStatusColor();
    }

    /// <summary>The status line is secondary text normally, red when it reports a problem.</summary>
    private void UpdateHardwareStatusColor()
    {
        string key = _vm?.HardwareStatusIsError == true ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush";
        HardwareStatus.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[key];
    }

    /// <summary>A measurement opens the alignment pop-up first (with a stage, only when its Z align failed: <paramref name="note"/>
    /// says why); true = aligned, go ahead.</summary>
    private Task<bool> AlignBeforeMeasureAsync(string actionText, string? note)
        => _vm is null || XamlRoot is null
            ? Task.FromResult(false)
            : Dialogs.AlignmentDialog.AlignAsync(_vm, XamlRoot, actionText, note);

    /// <summary>System Calibration: the guided dialog on FS-API v2 firmware; otherwise explains where to do it. With the source
    /// waveplate rotator installed it needs firmware that calibrates with it (9.16); on older firmware it explains why not.</summary>
    private async void SystemCalibration_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not MeasurementViewModel vm || XamlRoot is null) return;
            var api = Services.AppServices.FsApi;
            // Not while something else uses the instrument, nor during the connect handshake (its API info, which says what
            // the firmware can do, isn't read yet).
            string? refusal = CalibrationBlockedText(vm) is { } blocked ? blocked
                : !SystemCalibrationViewModel.IsAvailable(api)
                ? "This instrument's firmware can't run System Calibration from FS Studio (it needs firmware 9.x " +
                  "or later, and a polarizer motor). Run it from the instrument's web page: Cal/Test ▸ System Calibration."
                : Calibration.SystemCalRunner.WaveplateMustBeRemoved(api.Api2Info) ? Calibration.SystemCalRunner.WaveplateRemoveText
                : null;
            if (refusal is not null)
            {
                await new ContentDialog
                {
                    Title = "System Calibration",
                    Content = new TextBlock { Text = refusal, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
                    CloseButtonText = "OK",
                    XamlRoot = XamlRoot,
                }.ShowAsync();
                return;
            }
            await new Dialogs.SystemCalibrationDialog(vm) { XamlRoot = XamlRoot }.ShowAsync();
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("System Calibration dialog failed", ex);
        }
    }

    private async void FastModeFlyout_Opening(object sender, object e)
    {
        if (_vm is not null)
            await _vm.Dynamic.EnsureFastWavelengthsAsync();
    }

    /// <summary>Align Sample: with a mapping stage, its Z auto-align; otherwise the alignment view, to align the sample by hand
    /// (its button closes it).</summary>
    private async void AlignSample_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_vm is null || XamlRoot is null || _vm.Map.IsRunning || _vm.IsBusy) return;
            if (_vm.Map.HasStage)
            {
                if (_vm.Map.AlignZCommand.CanExecute(null)) await _vm.Map.AlignZCommand.ExecuteAsync(null);
                return;
            }
            await Dialogs.AlignmentDialog.AlignAsync(_vm, XamlRoot, "Done");
        }
        catch (Exception ex) { Services.AppLog.Error("Align Sample failed", ex); }
    }

    private void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        // Two modes: Measure (by recipe: Single Point or a map; MeasurementPanelMode.Map) and Real Time.
        var mode = ReferenceEquals(sender, TimeSeriesButton) ? MeasurementPanelMode.Dynamic : MeasurementPanelMode.Map;
        if (DataContext is MeasurementViewModel vm) vm.SelectedPanelMode = mode;
        UpdateModeButtons(mode);
    }

    /// <summary>Segmented-toggle look: the selected segment gets a light fill and accent text, the other stays bare.</summary>
    private void UpdateModeButtons(MeasurementPanelMode mode)
    {
        static Microsoft.UI.Xaml.Media.Brush R(string key) => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[key];
        void Style(Button b, bool selected)
        {
            b.Background = selected ? R("SubtleFillColorSecondaryBrush") : R("SubtleFillColorTransparentBrush");
            b.Foreground = selected ? R("AccentTextFillColorPrimaryBrush") : R("TextFillColorSecondaryBrush");
            b.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
        Style(TimeSeriesButton, mode == MeasurementPanelMode.Dynamic);
        Style(MapButton, mode == MeasurementPanelMode.Map);
    }

    // ---- Measurement history ------------------------------------------------------------------------

    /// <summary>The history's own note line, under its title: a save's outcome, or a file that couldn't be read. Shown
    /// whatever the connection (the status line says that), red for a problem; null clears it. The next change to the list
    /// or the next save replaces it.</summary>
    private void ShowLogNote(string? text, bool error = false)
    {
        LogNote.Text = text ?? string.Empty;
        LogNote.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush"];
        LogNote.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Click a logged measurement: load it into Analysis.</summary>
    private void LogList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (IsModifierDown(Windows.System.VirtualKey.Control) || IsModifierDown(Windows.System.VirtualKey.Shift))
            return;   // building a multi-selection, not opening
        if (e.ClickedItem is MeasurementLogItem item && _vm is not null && !_vm.Log.Open(item))
            ShowLogNote("That measurement's data file couldn't be read.", error: true);
    }

    private async void LogSave_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.Tag is MeasurementLogItem item && _vm is not null)
                await SaveItemOrSelectionAsync(item);
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Saving a logged measurement failed", ex);
            ShowLogNote($"Saving failed: {ex.Message}", error: true);
        }
    }

    private void LogDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MeasurementLogItem item) DeleteLogItem(item);
    }

    /// <summary>
    /// Deletes a row of the history. The row is taken out of the selection first, while it is still in the list.
    /// Removed while selected, its visual goes back to the list's pool still marked as selected but without its
    /// selection bar, and the next row that reuses it crashes the framework when the pointer enters it (WinUI:
    /// CListViewBaseItemChrome::SetSelectionIndicatorBackground uses the bar without a check; the crash of
    /// 2026-12-03). OnActiveSelectionNeeded selects the active measurement's row again after the list has changed.
    /// </summary>
    private void DeleteLogItem(MeasurementLogItem item)
    {
        LogList.SelectedItems.Remove(item);
        _vm?.Log.Delete(item);
    }

    private async void LogRename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MeasurementLogItem item) await RenameAsync(item);
    }

    // Right-click menu: the row's item is captured when the menu opens (MenuFlyout items don't carry it).
    private MeasurementLogItem? _menuItem;

    private void LogItemMenu_Opening(object sender, object e)
        => _menuItem = ((sender as MenuFlyout)?.Target as FrameworkElement)?.DataContext as MeasurementLogItem;

    private async void LogMenuRename_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item) await RenameAsync(item);
    }

    private async void LogMenuSave_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_menuItem is { } item && _vm is not null) await SaveItemOrSelectionAsync(item);
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Saving a logged measurement failed", ex);
            ShowLogNote($"Saving failed: {ex.Message}", error: true);
        }
    }

    private void LogMenuDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item) DeleteLogItem(item);
    }

    /// <summary>
    /// Keeps the loaded measurement's row selected (blue bar + highlight) so the history always shows which
    /// one is in Analysis — after a new measurement, an open, or a list rebuild (rename/delete/restore).
    /// Deferred one tick so the ListView has realized the rebuilt items. A user's multi-selection that
    /// already includes the active row is left alone.
    /// </summary>
    private void OnActiveSelectionNeeded(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() =>
        {
            ShowLogNote(null);   // the list changed, or another measurement is shown: the last note is old
            if (_vm?.Log.ActiveItem is not { } active) return;
            if (LogList.SelectedItems.Count > 1 && LogList.SelectedItems.Contains(active)) return;
            // Only the newest is listed until "N more" is on: an older active one shows once it is.
            LogList.SelectedItem = _vm.Log.VisibleItems.Contains(active) ? active : null;
        });

    /// <summary>"N more" shows the earlier measurements in the same list (again to show just the newest).</summary>
    private void LogMoreToggle_Click(object sender, RoutedEventArgs e)
    {
        bool open = LogMoreToggle.IsChecked == true;
        LogMoreGlyph.Glyph = open ? "" : "";
        ToolTipService.SetToolTip(LogMoreToggle, open ? "Show just the newest measurement" : "Show the earlier measurements");
    }

    private static bool IsModifierDown(Windows.System.VirtualKey key)
        => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private System.Collections.Generic.List<MeasurementLogItem> SelectedLogItems()
        => LogList.SelectedItems.OfType<MeasurementLogItem>().ToList();

    private void LogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int n = LogList.SelectedItems.Count;
        SaveSelectedButton.Visibility = n > 1 ? Visibility.Visible : Visibility.Collapsed;
        SaveSelectedText.Text = $"Save selected ({n})";
    }

    private async void SaveSelected_Click(object sender, RoutedEventArgs e)
    {
        try { await SaveManyAsync(SelectedLogItems()); }
        catch (Exception ex)
        {
            Services.AppLog.Error("Saving selected measurements failed", ex);
            ShowLogNote($"Saving failed: {ex.Message}", error: true);
        }
    }

    /// <summary>Saves the row's measurement — or every selected one when the row is part of a multi-selection.</summary>
    private async Task SaveItemOrSelectionAsync(MeasurementLogItem item)
    {
        ShowLogNote(null);
        var selected = SelectedLogItems();
        if (selected.Count > 1 && selected.Contains(item)) await SaveManyAsync(selected);
        else if (_vm is not null) await _vm.Log.SaveAsync(item);
    }

    /// <summary>
    /// Saves several measurements at once: one destination folder (Browse) and an editable file name per
    /// measurement (prefilled with its name). Names must be non-empty, unique and not already in the folder.
    /// </summary>
    private async Task SaveManyAsync(System.Collections.Generic.List<MeasurementLogItem> items)
    {
        if (items.Count == 0 || XamlRoot is null) return;
        if (items.Count == 1) { if (_vm is not null) await _vm.Log.SaveAsync(items[0]); return; }

        string folder = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var folderText = new TextBlock { Text = folder, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) =>
        {
            try
            {
#if HAS_UNO
                await Task.CompletedTask;
                string? pickedPath = Tutorial.MacFileDialogs.PickFiles(folder, "Choose a folder", Array.Empty<string>(), folders: true).FirstOrDefault();
#else
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                if (App.MainWindow is not null)
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
                string? pickedPath = (await picker.PickSingleFolderAsync())?.Path;
#endif
                if (pickedPath is not null) { folder = pickedPath; folderText.Text = folder; }
            }
            catch (Exception ex) { Services.AppLog.Error("Folder picker failed", ex); }
        };
        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var folderLabel = new TextBlock { Text = "Folder", VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(folderText, 1);
        Grid.SetColumn(browse, 2);
        folderRow.Children.Add(folderLabel);
        folderRow.Children.Add(folderText);
        folderRow.Children.Add(browse);

        var rows = new StackPanel { Spacing = 10 };
        var boxes = new System.Collections.Generic.List<(MeasurementLogItem Item, TextBox Box)>();
        foreach (var it in items)
        {
            var box = new TextBox
            {
                Header = $"{it.Entry.Time:yyyy-MM-dd HH:mm:ss}  ·  {it.Entry.Kind}",
                Text = SafeFileName(it.DefaultName),
                PlaceholderText = "File name",
            };
            SelectAllOnFocus.Attach(box);
            boxes.Add((it, box));
            rows.Children.Add(box);
        }
        var error = new TextBlock
        {
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var content = new StackPanel { Width = 440, Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = $"Save {items.Count} measurements. Name each file (saved as Film Sense data, .txt).",
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(folderRow);
        content.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 360 });
        content.Children.Add(error);

        var dialog = new ContentDialog
        {
            Title = "Save measurements",
            Content = content,
            PrimaryButtonText = "Save all",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var names = boxes.Select(b => SafeFileName(b.Box.Text.Trim())).ToList();
            string? problem =
                !System.IO.Directory.Exists(folder) ? "Choose a folder that exists."
                : names.Any(string.IsNullOrWhiteSpace) ? "Every measurement needs a file name."
                // By the file names written ("Wafer" and "Wafer.txt" are one file).
                : names.Select(WithTxt).GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } dup ? $"\"{dup.Key}\" is used more than once."
                : names.FirstOrDefault(n => System.IO.File.Exists(System.IO.Path.Combine(folder, WithTxt(n)))) is { } exists ? $"\"{WithTxt(exists)}\" already exists in that folder."
                : null;
            if (problem is not null)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // One file that can't be written (open in another program, a read-only folder) doesn't stop the rest; each is named.
        int saved = 0;
        var failed = new System.Collections.Generic.List<string>();
        foreach (var (it, box) in boxes)
        {
            string name = WithTxt(SafeFileName(box.Text.Trim()));
            var bytes = Services.MeasurementLog.ReadData(it.Entry);
            if (bytes is null)
            {
                failed.Add($"{name} (its data file couldn't be read)");
                continue;
            }
            string path = System.IO.Path.Combine(folder, name);
            try
            {
                await System.IO.File.WriteAllBytesAsync(path, bytes);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                Services.AppLog.Error($"Saving a logged measurement to {path} failed", ex);
                failed.Add($"{name} ({ex.Message})");
                continue;
            }
            Services.MeasurementLog.CopyImages(it.Entry, path);
            saved++;
        }
        Services.LastFolder.Note(System.IO.Path.Combine(folder, "x.txt"));
        ShowLogNote(failed.Count == 0
            ? $"Saved {saved} measurement{(saved == 1 ? "" : "s")} to {folder}."
            : $"Saved {saved} of {boxes.Count} to {folder}. Couldn't write {string.Join("; ", failed)}.", error: failed.Count > 0);
    }

    private static string SafeFileName(string name)
    {
        foreach (char c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    private static string WithTxt(string name)
        => name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? name : name + ".txt";

    /// <summary>Rename dialog: changes the entry's display name (and its default save name) only.</summary>
    private async Task RenameAsync(MeasurementLogItem item, bool isNew = false)
    {
        if (_vm is null || XamlRoot is null) return;
        try
        {
            var box = new TextBox { Text = item.Entry.Name ?? item.DefaultName, MinWidth = 320 };
            SelectAllOnFocus.Attach(box);
            box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
            var dialog = new ContentDialog
            {
                Title = isNew ? "Name this measurement" : "Rename measurement",
                Content = box,
                PrimaryButtonText = isNew ? "Save name" : "Rename",
                CloseButtonText = isNew ? "Skip" : "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                _vm.Log.Rename(item, box.Text);
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Renaming a logged measurement failed", ex);
        }
    }

    /// <summary>Saves a logged measurement's data file where the user picks.</summary>
    private async Task<string?> OnSaveDataRequestedAsync(byte[] bytes, string defaultName)
    {
        IntPtr hwnd = App.MainWindow is null
            ? IntPtr.Zero
            : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = FilmSenseStudio.Services.LastFolder.Path
            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string? path = FilmSenseStudio.Tutorial.NativeOpenFileDialog.PickSaveFile(
            hwnd, start, "Save Measurement Data",
            defaultName, ("Film Sense Data", ".txt"));
        if (path is null) return null;

        FilmSenseStudio.Services.LastFolder.Note(path);
        try
        {
            await System.IO.File.WriteAllBytesAsync(path, bytes);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // The picker confirmed it, so the user would take it as written (open in another program, a read-only folder).
            Services.AppLog.Error($"Saving a logged measurement to {path} failed", ex);
            ShowLogNote($"Couldn't write {System.IO.Path.GetFileName(path)}: {ex.Message}", error: true);
            return null;
        }
        return path;
    }
}
