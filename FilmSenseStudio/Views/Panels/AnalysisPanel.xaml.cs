using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Tutorial;
using FilmSenseStudio.ViewModels;
using FilmSenseStudio.Views.Dialogs;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Globalization.NumberFormatting;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace FilmSenseStudio.Views.Panels;

public sealed partial class AnalysisPanel : UserControl
{
    private readonly LayerStackViewModel _vm = new();
    private readonly SystemModelViewModel _sysVm = new();
    private FrameworkElement? _addCauchyItem;
    private FrameworkElement? _addFromFileItem;

    /// <summary>Width the panel needs to show its whole toolbar: the buttons' natural widths, the spacing between them
    /// and the panel's padding (0 before the first layout).</summary>
    public double RequiredWidth
    {
        get
        {
            double w = 0;
            int n = 0;
            foreach (var child in AnalysisToolbar.Children)
            {
                if (child.Visibility != Visibility.Visible) continue;
                w += child.DesiredSize.Width;
                n++;
            }
            if (n == 0 || w <= 0) return 0;
            var pad = ((Grid)AnalysisToolbar.Parent).Padding;
            return Math.Ceiling(w + AnalysisToolbar.Spacing * (n - 1) + pad.Left + pad.Right);
        }
    }

    public AnalysisPanel()
    {
        InitializeComponent();
        DataContext = _vm;

        foreach (var kind in LayerFactory.MaterialKinds)
            AddKindItems.Children.Add(MakeAddKindButton(kind));
        AddAboveFlyout.Opened += AddFlyout_Opened;

        // Same type-the-name experience everywhere a material can be chosen.
        AddLayerButton.ContextFlyout = CreateMaterialPickerFlyout(async m =>
        {
            if (await MaybeResolveCoupledAsync(m) is { } r)
                _vm.AddLayer(r.Material, r.Label, above: false);
        });
        ReplaceMaterialButton.Flyout = CreateMaterialPickerFlyout(async m =>
        {
            if (await MaybeResolveCoupledAsync(m, replacing: true) is { } r)
                _vm.ReplaceSelectedMaterial(r.Material, r.Label);
        });

        ModelResetFlyout.Opening += (_, _) => PopulateHistory();
        HookMsaTable();
        FileFlyout.Opening += (_, _) => Services.AppServices.Tutorials.NotifyFileFlyoutOpened();
        AddAboveFlyout.Opening += (_, _) => Services.AppServices.Tutorials.NotifyAddLayerFlyoutOpened();
        AddLayerButton.Click += (_, _) => Services.AppServices.Tutorials.NotifyAddLayerFlyoutOpened();

        // Cap the angle-offset box at 4 decimal places in the text (a fit can return long decimals,
        // e.g. 1.30000004); the bound AngleOffset value itself keeps full precision.
        AngleOffsetBox.NumberFormatter = MakeOffsetFormatter();

        // The model options' value boxes: Shift+wheel nudges, a plain wheel scrolls the panel, a click selects the value.
        NumberBox[] optionBoxes = { NonUniformityBox, AngleSpreadBox, BacksidePercentBox, AngleOffsetBox, DeltaOffset1Box, DeltaOffset2Box, IntensityFitWeightBox };
        ShiftWheel.Attach(optionBoxes);
        SelectAllOnFocus.Attach(optionBoxes);

        // Flyout content is not in the panel's visual tree, so give the Options menu its context.
        OptionsFlyoutPanel.DataContext = _vm;

        // System Model mode: the System chip's editor replaces the layer editor.
        SystemPanelHost.DataContext = _sysVm;
        _sysVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemModelViewModel.IsActive)) UpdateSystemModeUi();
        };
        // A Mueller element model (retarder, polarizer): its editor replaces the layer stack too.
        ElementPanelHost.Content = new ElementEditorView();
        Services.AppServices.Analysis.ModelChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateSystemModeUi);
        UpdateSystemModeUi();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // ---- Layer stack: selection and drag-and-drop ------------------------------
    // The stack is a plain list (not a ListView, whose own press and drag handling kept the open parameters'
    // controls from getting their clicks): a click on a row's name line selects it, and that line drags the layer.
    // A drop on a row's upper half puts the layer above it, on the lower half below it; Shift+drop below the
    // substrate moves a film to the substrate's back.

    private LayerRowViewModel? _draggedLayerRow;
    private bool _dragShiftHeld;

    /// <summary>A click selects the layer (its parameters open); Shift+click keeps another layer open as well (again:
    /// closes it), so several can be open at once.</summary>
    private void LayerRow_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LayerRowViewModel row }) return;
        bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (shift && _vm.SelectedRow != null && !ReferenceEquals(_vm.SelectedRow, row))
        {
            _vm.ToggleKeepOpen(row);
            e.Handled = true;
            return;
        }
        _vm.SelectedRow = row;
    }

    private void LayerRow_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is not LayerRowViewModel row || row.IsSubstrate)
        {
            // The substrate row stays put; films move around it (or below it, to replace it).
            args.Cancel = true;
            return;
        }
        _draggedLayerRow = row;
        _dragShiftHeld = false;
        args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        args.Data.SetText(row.Name);
    }

    private void LayerRow_DropCompleted(UIElement sender, DropCompletedEventArgs args) => _draggedLayerRow = null;

    /// <summary>The drop goes below <paramref name="item"/> when the pointer is on its lower half.</summary>
    private static bool DropsBelow(FrameworkElement item, DragEventArgs e) => e.GetPosition(item).Y > item.ActualHeight / 2;

    private static void ShowDropLine(FrameworkElement item, bool? below)
    {
        if (item.FindName("DropAbove") is UIElement above) above.Visibility = below == false ? Visibility.Visible : Visibility.Collapsed;
        if (item.FindName("DropBelow") is UIElement under) under.Visibility = below == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LayerItem_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedLayerRow is null || sender is not FrameworkElement item) return;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = false;
        _dragShiftHeld = (e.Modifiers & Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Shift) != 0;
        ShowDropLine(item, DropsBelow(item, e));
    }

    private void LayerItem_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement item) ShowDropLine(item, null);
    }

    private void LayerItem_Drop(object sender, DragEventArgs e)
    {
        var dragged = _draggedLayerRow;
        _draggedLayerRow = null;
        if (sender is not FrameworkElement { DataContext: LayerRowViewModel target } item) return;
        ShowDropLine(item, null);
        if (dragged is null) return;

        int from = _vm.Rows.IndexOf(dragged);
        int to = _vm.Rows.IndexOf(target) + (DropsBelow(item, e) ? 1 : 0);
        if (from < 0 || to < 0) return;
        if (from < to) to--;
        if (to != from) _vm.Rows.Move(from, to);
        _vm.CompleteLayerDrag(dragged, _dragShiftHeld);
    }

    /// <summary>The template root of a layer's row in the stack (its named parts are found from it).</summary>
    private FrameworkElement? RowElement(LayerRowViewModel row) =>
        LayerList.ContainerFromItem(row) is DependencyObject c && VisualTreeHelper.GetChildrenCount(c) > 0
            ? VisualTreeHelper.GetChild(c, 0) as FrameworkElement
            : null;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var reg = TutorialTargetRegistry.Current;
        Services.AppServices.Analysis.ModelChanged += OnModelChangedSyncRough;
        SyncRoughApproachCombo();

        reg.Register(TutorialTargetIds.AnalysisFileButton, FileButton);
        reg.Register(TutorialTargetIds.AnalysisOpenFsData, OpenFsDataItem);
        reg.Register(TutorialTargetIds.AnalysisAddButton, AddLayerButton);
        reg.Register(TutorialTargetIds.AnalysisGenerateButton, GenerateButton);
        reg.Register(TutorialTargetIds.AnalysisFitButton, FitButton);
        // The thickness box, its Fit and the parameter editor live in the selected layer's row: they register
        // themselves as they load (ThicknessText_Loaded, ParamCell_Loaded, LayerEditor_Loaded).
        reg.Register(TutorialTargetIds.AnalysisRoughnessToggle, RoughnessToggle);
        reg.Register(TutorialTargetIds.AnalysisResetButton, ResetButton);
        reg.Register(TutorialTargetIds.AnalysisResetHistoryList, HistoryList);
        reg.Register(TutorialTargetIds.AnalysisLayerList, LayerList);
        reg.Register(TutorialTargetIds.AnalysisFitStatus, FitStatusText);
        reg.Register(TutorialTargetIds.AnalysisSaveProject, SaveProjectItem);
        reg.Register(TutorialTargetIds.AnalysisOpenProject, OpenProjectItem);
        reg.Register(TutorialTargetIds.AnalysisClearModel, ClearModelItem);
        reg.Register(TutorialTargetIds.AnalysisRemoveLayerButton, RemoveLayerButton);
        reg.Register(TutorialTargetIds.AnalysisModelButton, ModelButton);
        if (_addCauchyItem is not null)
            reg.Register(TutorialTargetIds.AnalysisAddCauchy, _addCauchyItem);
        if (_addFromFileItem is not null)
            reg.Register(TutorialTargetIds.AnalysisAddFromFile, _addFromFileItem);

        Services.AppServices.Tutorials.PrepareRequested += OnTutorialPrepare;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Services.AppServices.Analysis.ModelChanged -= OnModelChangedSyncRough;
        Services.AppServices.Tutorials.PrepareRequested -= OnTutorialPrepare;
        var reg = TutorialTargetRegistry.Current;
        reg.Unregister(TutorialTargetIds.AnalysisFileButton);
        reg.Unregister(TutorialTargetIds.AnalysisOpenFsData);
        reg.Unregister(TutorialTargetIds.AnalysisAddButton);
        reg.Unregister(TutorialTargetIds.AnalysisAddCauchy);
        reg.Unregister(TutorialTargetIds.AnalysisAddFromFile);
        reg.Unregister(TutorialTargetIds.AnalysisGenerateButton);
        reg.Unregister(TutorialTargetIds.AnalysisFitButton);
        reg.Unregister(TutorialTargetIds.AnalysisThicknessBox);
        reg.Unregister(TutorialTargetIds.AnalysisThicknessFit);
        reg.Unregister(TutorialTargetIds.AnalysisParamEditor);
        reg.Unregister(TutorialTargetIds.AnalysisRoughnessToggle);
        reg.Unregister(TutorialTargetIds.AnalysisResetButton);
        reg.Unregister(TutorialTargetIds.AnalysisResetHistoryList);
        reg.Unregister(TutorialTargetIds.AnalysisLayerList);
        reg.Unregister(TutorialTargetIds.AnalysisFitStatus);
        reg.Unregister(TutorialTargetIds.AnalysisSaveProject);
        reg.Unregister(TutorialTargetIds.AnalysisOpenProject);
        reg.Unregister(TutorialTargetIds.AnalysisClearModel);
        reg.Unregister(TutorialTargetIds.AnalysisRemoveLayerButton);
        reg.Unregister(TutorialTargetIds.AnalysisModelButton);
    }

    private void OnTutorialPrepare(object? sender, TutorialPrepareAction action)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (action)
            {
                case TutorialPrepareAction.OpenFileFlyout:
                    FileFlyout.ShowAt(FileButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Bottom });
                    break;
                case TutorialPrepareAction.OpenAddAboveFlyout:
                    AddAboveFlyout.ShowAt(AddLayerButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Bottom });
                    break;
                case TutorialPrepareAction.SelectCauchyFilm:
                {
                    var film = _vm.Rows.FirstOrDefault(r => !r.IsSubstrate && r.Layer.Material is CauchyModel);
                    if (film is not null)
                        _vm.SelectedRow = film;
                    // Param checkboxes re-load after selection — retry bring-into-view so the coach arrow can attach.
                    BringTutorialTargetIntoView();
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, BringTutorialTargetIntoView);
                    var retry = DispatcherQueue.CreateTimer();
                    retry.Interval = TimeSpan.FromMilliseconds(120);
                    retry.IsRepeating = false;
                    retry.Tick += (_, _) => BringTutorialTargetIntoView();
                    retry.Start();
                    break;
                }
                case TutorialPrepareAction.BringTargetIntoView:
                    BringTutorialTargetIntoView();
                    break;
                case TutorialPrepareAction.ShowResetHistoryFlyout:
                    PopulateHistory();
                    FlyoutBase.ShowAttachedFlyout(ResetButton);
                    break;
                case TutorialPrepareAction.DemoSaveLayer:
                    _ = RunSaveLayerShowcaseAsync();
                    break;
            }
        });
    }

    private bool _saveShowcaseRunning;

    /// <summary>Tutorial showcase for the save-layer step: select the film, open its REAL context
    /// menu, tint the actual "Save layer..." item so it is unmissable (popups draw above the coach
    /// overlay), hold a few seconds, then close and advance. No simulated visuals, no input
    /// injection, nothing written to disk.</summary>
    private async System.Threading.Tasks.Task RunSaveLayerShowcaseAsync()
    {
        if (_saveShowcaseRunning) return;
        _saveShowcaseRunning = true;
        var tutorials = Services.AppServices.Tutorials;
        try
        {
            tutorials.SaveLayerDemoActive = true;
            var film = _vm.Rows.FirstOrDefault(r => !r.IsSubstrate && r.Layer.Material is CauchyModel);
            if (film is null) return;
            _vm.SelectedRow = film;                          // expand the layer on screen
            await System.Threading.Tasks.Task.Delay(900);

            var anchor = TutorialTargetRegistry.Current.Resolve(TutorialTargetIds.AnalysisFilmLayerName)
                ?? TutorialTargetRegistry.Current.Resolve(TutorialTargetIds.AnalysisLayerList);
            if (anchor is null) return;

            var menu = BuildLayerContextMenu(film);
            menu.ShowAt(anchor);
            if (TutorialTargetRegistry.Current.Resolve(TutorialTargetIds.AnalysisSaveLayerItem) is MenuFlyoutItem save
                && Application.Current.Resources["FsAccentBrush"] is Microsoft.UI.Xaml.Media.SolidColorBrush accent)
            {
                var tint = accent.Color;
                tint.A = 48;
                save.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(tint);
                save.BorderBrush = accent;
                save.BorderThickness = new Thickness(1.5);
            }
            await System.Threading.Tasks.Task.Delay(5200);   // narration points at the highlighted item
            menu.Hide();
        }
        catch { }
        finally
        {
            tutorials.SaveLayerDemoActive = false;
            tutorials.NotifySaveLayerInvoked(force: true);   // the step always moves on
            _saveShowcaseRunning = false;
        }
    }

    private void BringTutorialTargetIntoView()
    {
        var step = Services.AppServices.Tutorials.CurrentStep;
        var el = TutorialTargetRegistry.Current.Resolve(step?.TargetId);
        el?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0.5 });
    }

    private void LayerName_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not LayerRowViewModel row) return;
        if (row.IsSubstrate) return;
        // Only the actual FILM row owns this target — the EMA roughness row is also non-substrate
        // and used to steal the key, then wipe it on unload when roughness was turned off (which
        // silently killed the save-layer demo).
        if (row.Layer.Material is EMAModel) return;
        TutorialTargetRegistry.Current.Register(TutorialTargetIds.AnalysisFilmLayerName, fe);
        fe.Unloaded += (_, _) => TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.AnalysisFilmLayerName, fe);
    }

    /// <summary>Registers <paramref name="element"/> as a tutorial target while it is loaded (the newest one owns the id).</summary>
    private static void RegisterWhileLoaded(string id, FrameworkElement element)
    {
        TutorialTargetRegistry.Current.Register(id, element);
        element.Unloaded += (_, _) => TutorialTargetRegistry.Current.Unregister(id, element);
    }

    internal void LayerEditor_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe) RegisterWhileLoaded(TutorialTargetIds.AnalysisParamEditor, fe);
    }

    /// <summary>
    /// The parameters open inside the layer list: arrow keys there that no box used (a check box has focus)
    /// must not reach the list, which would select another layer.
    /// </summary>
    internal void LayerEditor_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Left
            or Windows.System.VirtualKey.Right or Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown
            or Windows.System.VirtualKey.Home or Windows.System.VirtualKey.End)
            e.Handled = true;
    }

    // ---- The open layer's parameters, and a layer's thickness on its row -----------------------------------
    // Click a parameter for its settings (value, bounds, MSA, coupling); right-click to fit it or not (a fit one has
    // the star, its value bold); Shift+wheel to nudge. A layer's thickness on its row works the same way.

    /// <summary>
    /// The parameter a cell shows: its Tag (x:Bind to the item). The parameters' ItemsRepeater gives its x:Bind
    /// template the item without setting the cell's DataContext to it, so every handler that looked there found
    /// nothing: clicks, right-clicks and Shift+wheel all did nothing.
    /// </summary>
    private static ParamRowViewModel? CellRow(FrameworkElement cell) => cell.Tag as ParamRowViewModel ?? cell.DataContext as ParamRowViewModel;

    internal async void ParamCell_Tapped(object sender, TappedRoutedEventArgs e)
    {
        try
        {
            if (sender is not FrameworkElement fe || CellRow(fe) is not { } row)
            {
                Services.AppLog.Warn("A parameter was tapped, but its row could not be found.");
                return;
            }
            e.Handled = true;
            if (row.IsCoupled) ShowCouplingFlyout(fe, (row.Param, row.ApplyEdited));   // change or unlink the coupling
            else await EditParameterAsync(row.Param, row.ApplyEdited, anchor: fe);
        }
        catch (Exception ex) { Services.AppLog.Error("Opening a parameter's settings failed", ex); }
    }

    internal void ParamCell_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        if (sender is not FrameworkElement fe || CellRow(fe) is not { NotCoupled: true } row) return;
        if (!CtrlDown()) row.Fit = !row.Fit;
        else if (!CanToggleMsa(row.IsMSA)) _vm.FitStatus = MsaNeedsSamples;
        else { row.IsMSA = !row.IsMSA; AfterMsaToggled(row.Name, row.IsMSA); }
    }

    private static bool CtrlDown() => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>A parameter becomes multi-sample (MSA) only while several samples are loaded (the MSA toggles show only
    /// then); one that already is can still be switched back.</summary>
    private static bool CanToggleMsa(bool isMsa) => isMsa || Services.AppServices.Analysis.IsMultiSample;

    private const string MsaNeedsSamples = "Multi-sample (MSA) needs several samples loaded.";

    /// <summary>Ctrl+right-click switched a parameter's multi-sample (MSA) designation: the samples follow it.</summary>
    private void AfterMsaToggled(string name, bool msa)
    {
        Services.AppServices.Analysis.SyncSharedParametersToAllSamples();
        RefreshMsaTable();
        _vm.FitStatus = msa ? $"{name} is multi-sample (MSA): its own value in each sample."
                            : $"{name} is shared by all samples again.";
    }

    private Microsoft.UI.Xaml.Input.PointerEventHandler? _cellWheelHandler;

    internal void ParamCell_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || CellRow(fe) is not { } row) return;
        _cellWheelHandler ??= ParamCell_PointerWheelChanged;
        fe.RemoveHandler(UIElement.PointerWheelChangedEvent, _cellWheelHandler);
        fe.AddHandler(UIElement.PointerWheelChangedEvent, _cellWheelHandler, handledEventsToo: true);

        // Tutorial targets: a parameter's value and its fit are one control now.
        RegisterWhileLoaded(row.Name switch
        {
            "A" => TutorialTargetIds.AnalysisParamAFit,
            "B" => TutorialTargetIds.AnalysisParamBFit,
            "C" => TutorialTargetIds.AnalysisParamCFit,
            _ => $"Analysis.Param.{row.Name}.Fit",
        }, fe);
        if (row.Name == "A") RegisterWhileLoaded(TutorialTargetIds.AnalysisParamAValue, fe);
        else if (row.Name == "C") RegisterWhileLoaded(TutorialTargetIds.AnalysisParamCValue, fe);
    }

    /// <summary>Shift+wheel over a parameter nudges it (Ctrl+Shift finer, Alt+Shift coarser), as over a thickness.</summary>
    private void ParamCell_PointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || CellRow(fe) is not { NotCoupled: true } row) return;
        var mods = e.KeyModifiers;
        if (StepMultiplier(
                (mods & Windows.System.VirtualKeyModifiers.Shift) != 0,
                (mods & Windows.System.VirtualKeyModifiers.Control) != 0,
                (mods & Windows.System.VirtualKeyModifiers.Menu) != 0) is not double mult)
            return;
        int delta = e.GetCurrentPoint(fe).Properties.MouseWheelDelta;
        if (delta == 0) return;
        Services.AppServices.Tutorials.NotifyWorkingInteraction(viaArrows: false);
        row.Value += Math.Sign(delta) * mult * row.SmallStep * Services.ScrollSensitivity.Multiplier;
        e.Handled = true;
    }

    private void Thickness_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: LayerRowViewModel row }) return;
        args.Handled = true;   // the thickness's own right-click, not the layer menu
        if (!row.ThicknessNotCoupled) return;
        if (!CtrlDown()) row.ThicknessFit = !row.ThicknessFit;
        else if (!CanToggleMsa(row.ThicknessIsMSA)) _vm.FitStatus = MsaNeedsSamples;
        else { row.ThicknessIsMSA = !row.ThicknessIsMSA; AfterMsaToggled($"{row.Name} thickness", row.ThicknessIsMSA); }
    }

    /// <summary>The tutorial's thickness steps point at the film's thickness on its row (its value and its fit).</summary>
    private void ThicknessText_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LayerRowViewModel row } fe || row.IsSubstrate || row.Layer.Material is EMAModel) return;
        RegisterWhileLoaded(TutorialTargetIds.AnalysisThicknessBox, fe);
        RegisterWhileLoaded(TutorialTargetIds.AnalysisThicknessFit, fe);
    }

    /// <summary>NumberBox formatter that displays at most 4 decimal places (trailing zeros trimmed)
    /// by rounding the shown text to 0.0001; does not change the underlying bound value.</summary>
    private static DecimalFormatter MakeOffsetFormatter() => new()
    {
        IntegerDigits = 1,
        FractionDigits = 0,
        IsGrouped = false,
        IsDecimalPointAlwaysDisplayed = false,
        NumberRounder = new IncrementNumberRounder
        {
            Increment = 0.0001,
            RoundingAlgorithm = RoundingAlgorithm.RoundHalfAwayFromZero,
        },
    };

    private void PopulateHistory()
    {
        var history = Services.AppServices.Analysis.History;
        // Most recent first.
        HistoryList.ItemsSource = System.Linq.Enumerable.Reverse(history).ToList();
        HistoryEmptyText.Visibility = history.Count == 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private void HistoryList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is Analysis.ModelSnapshot snapshot)
        {
            Services.AppServices.Analysis.RestoreSnapshot(snapshot);
            Services.AppServices.Tutorials.NotifyResetInvoked();
        }

        ModelResetFlyout.Hide();
    }

    /// <summary>Left-click on the reset button: restore the most recent saved state (the first entry in
    /// the model-history list). Right-click drops the full list down at the button.</summary>
    private void ResetMostRecent_Click(object sender, RoutedEventArgs e)
    {
        // Revert to the most recent state that DIFFERS from the current model (the newest snapshot is
        // usually "After fit" == current, so restoring it would do nothing). Repeated clicks step back.
        Services.AppServices.Analysis.RestoreMostRecent();
        Services.AppServices.Tutorials.NotifyResetInvoked();
    }

    /// <summary>Right-click on the reset button: show the model-history list anchored under the button.</summary>
    private void ResetHistory_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            PopulateHistory();
            Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(fe);
            Services.AppServices.Tutorials.NotifyResetHistoryOpened();
            e.Handled = true;
        }
    }

    /// <summary>Shows the loaded measurement's metadata (file, data types, wavelength range, angles,
    /// depolarization) in a read-only, selectable info dialog. Works for single- and multi-sample loads.</summary>
    private async void DataInfo_Click(object sender, RoutedEventArgs e)
    {
        var session = Services.AppServices.Analysis;
        var content = new StackPanel { Spacing = 2 };
        var cardBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"];
        var strokeBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];

        TextBlock HeaderText(string t, double top = 8) => new()
        {
            Text = t,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, top, 0, 2),
        };

        void Header(string t) => content.Children.Add(HeaderText(t));

        void Row(string key, string value)
        {
            var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var k = new TextBlock { Text = key, Opacity = 0.7 };
            var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetColumn(v, 1);
            grid.Children.Add(k);
            grid.Children.Add(v);
            content.Children.Add(grid);
        }

        TextBlock Note(string t) => new()
        {
            Text = t,
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };

        // ---- Read-only description ----------------------------------------------------------------------
        if (!string.IsNullOrEmpty(session.LastFileName))
            Row("File", session.LastFileName);

        var samples = session.Store.Samples;
        if (samples.Count > 0)
        {
            Row("Samples", samples.Count.ToString());
            foreach (var s in samples)
            {
                Header(string.IsNullOrEmpty(s.Label) ? s.DataType.ToString() : $"{s.Label}  ·  {s.DataType}");
                DescribeSample(s, Row);
            }
        }
        else if (session.MeasuredData != null)
        {
            Header("Ellipsometry");
            DescribeEll(session.MeasuredData, Row);
        }
        else if (session.MeasuredIntensity != null)
        {
            Header("Intensity");
            DescribeIntensity(session.MeasuredIntensity, Row);
        }
        else
        {
            Row("Status", "No data loaded.");
        }

        // ---- Fit selection card: angle(s) + wavelengths ---------------------------------------------------
        // Collect every angle-bearing dataset so the selections apply consistently across samples.
        var ellData = new List<EllipsometryData>();
        var intData = new List<IntensityData>();
        if (session.MeasuredData != null) ellData.Add(session.MeasuredData);
        if (session.MeasuredData?.Reflectance != null) intData.Add(session.MeasuredData.Reflectance);
        if (session.MeasuredData?.Transmittance != null) intData.Add(session.MeasuredData.Transmittance);
        if (session.MeasuredIntensity != null) intData.Add(session.MeasuredIntensity);
        foreach (var s in samples)
        {
            if (s.Data != null) ellData.Add(s.Data);
            if (s.Intensity != null) intData.Add(s.Intensity);
        }

        var card = new StackPanel { Spacing = 4 };
        content.Children.Add(new Border
        {
            Child = card,
            Background = cardBrush,
            BorderBrush = strokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 12),
            Margin = new Thickness(0, 14, 0, 0),
        });
        card.Children.Add(new TextBlock
        {
            Text = "Fit selection",
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });

        var angleSet = new SortedSet<double>();
        foreach (var d in ellData) foreach (var a in d.AnglesOfIncidence) angleSet.Add(a);
        foreach (var d in intData) foreach (var a in d.AnglesOfIncidence) angleSet.Add(a);
        var allAngles = angleSet.ToList();

        // An angle is "active" if a dataset that has it fits it: one with no selection fits all its angles.
        var angleSets = ellData.Select(d => (d.AnglesOfIncidence, d.SelectedAngles))
            .Concat(intData.Select(d => (d.AnglesOfIncidence, d.SelectedAngles))).ToList();
        bool IsActive(double a) => angleSets.Any(s => s.AnglesOfIncidence.Contains(a)
            && (s.SelectedAngles.Count == 0 || s.SelectedAngles.Contains(a)));

        // Angles as check boxes. A single angle is shown ticked and disabled: the fit cannot drop its
        // only angle (a fitted correction goes in the Analysis panel's Options -> Angle offset).
        var angleChecks = new List<(double Angle, CheckBox Box)>();
        if (allAngles.Count > 0)
        {
            card.Children.Add(HeaderText(allAngles.Count > 1 ? "Angles of incidence (included in fit)" : "Angle of incidence"));
            var anglePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            foreach (var a in allAngles)
            {
                var cb = new CheckBox { Content = $"{a:0.##}°", IsChecked = allAngles.Count == 1 || IsActive(a), MinWidth = 70 };
                if (allAngles.Count == 1) cb.IsEnabled = false;
                else angleChecks.Add((a, cb));
                anglePanel.Children.Add(cb);
            }
            card.Children.Add(anglePanel);
        }
        if (angleChecks.Count > 0)
        {
            // A dataset with none of its angles ticked would be fit at all of them (no selection means all), so its
            // last ticked angle can't be unticked, as with a single angle.
            void LockLastAngles()
            {
                var ticked = angleChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Angle).ToList();
                foreach (var (a, box) in angleChecks)
                    box.IsEnabled = box.IsChecked != true || !angleSets.Any(s => s.AnglesOfIncidence.Contains(a)
                        && s.AnglesOfIncidence.Where(ticked.Contains).All(t => t == a));
            }
            foreach (var (_, box) in angleChecks)
            {
                box.Checked += (_, _) => LockLastAngles();
                box.Unchecked += (_, _) => LockLastAngles();
            }
            LockLastAngles();
            card.Children.Add(Note("Unticked angles are left out of the fit. Each data set keeps at least one."));
        }

        var (fullMin, fullMax) = session.FullMeasuredWavelengthSpan();
        double rmin = double.IsFinite(session.VisibleRangeMin) ? session.VisibleRangeMin : fullMin;
        double rmax = double.IsFinite(session.VisibleRangeMax) ? session.VisibleRangeMax : fullMax;
        bool haveSpectral = double.IsFinite(fullMin) && double.IsFinite(fullMax) && fullMax > fullMin;

        // Film Sense (LED) data: tick individual LEDs. Spectroscopic data: a Min/Max range; every point
        // inside it is fit.
        var ledWavelengths = ellData
            .Where(d => d.LedLineshapes is { Count: > 0 } && d.Wavelengths != null)
            .SelectMany(d => d.Wavelengths)
            .Select(w => Math.Round(w, 2))
            .Distinct()
            .OrderBy(w => w)
            .ToList();
        bool isLed = haveSpectral && ledWavelengths.Count > 0;

        var ledChecks = new List<(double Wavelength, CheckBox Box)>();
        NumberBox minBox = null, maxBox = null;
        if (isLed)
        {
            card.Children.Add(HeaderText("LEDs included in fit (nm)", 12));
            // Equal-width columns: up to 8 LEDs on one line; more wrap into even rows (e.g. 12 -> 2x6),
            // so no lone LED spills onto a line of its own.
            int n = ledWavelengths.Count;
            int rows = (n + 7) / 8;
            int cols = (n + rows - 1) / rows;
            var ledGrid = new Grid { ColumnSpacing = 4, RowSpacing = 2 };
            for (int c = 0; c < cols; c++) ledGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int r = 0; r < rows; r++) ledGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < n; i++)
            {
                double w = ledWavelengths[i];
                bool inRange = w >= rmin - 0.01 && w <= rmax + 0.01;
                bool excluded = session.ExcludedWavelengths.Any(x => Math.Abs(x - w) < 0.01);
                var cb = new CheckBox { Content = $"{w:0.#}", IsChecked = inRange && !excluded, MinWidth = 0 };
                Grid.SetRow(cb, i / cols);
                Grid.SetColumn(cb, i % cols);
                ledChecks.Add((w, cb));
                ledGrid.Children.Add(cb);
            }
            card.Children.Add(ledGrid);
            card.Children.Add(Note("Unticked LEDs are left out of the fit. Leaving none ticked fits them all."));
        }
        else if (haveSpectral)
        {
            card.Children.Add(HeaderText("Wavelength range", 12));
            var rangePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            minBox = new NumberBox { Header = "Min (nm)", Value = Math.Round(rmin, 2), MinWidth = 130, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            maxBox = new NumberBox { Header = "Max (nm)", Value = Math.Round(rmax, 2), MinWidth = 130, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            rangePanel.Children.Add(minBox);
            rangePanel.Children.Add(maxBox);
            card.Children.Add(rangePanel);
            card.Children.Add(Note($"Full span {fullMin:0.##}–{fullMax:0.##} nm. Every point between Min and Max is fit."));
        }

        bool interactive = angleChecks.Count > 0 || haveSpectral;
        var dialog = new ContentDialog
        {
            Title = "Data Info",
            Content = new ScrollViewer { Content = content, MaxHeight = 600, HorizontalScrollMode = ScrollMode.Disabled, Padding = new Thickness(0, 0, 12, 0) },
            PrimaryButtonText = interactive ? "Apply" : null,
            CloseButtonText = "Close",
            DefaultButton = interactive ? ContentDialogButton.Primary : ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        // Wider than the ContentDialog default (548) so the fit-selection card has room.
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;
        content.MinWidth = 600;

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        // Apply angle selection: each dataset gets the checked angles it actually has. Everything checked
        // (or nothing checked) clears the selection = "use all", so the fit is never left with zero angles.
        if (angleChecks.Count > 0)
        {
            var checkedAngles = angleChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Angle).ToList();
            bool useAll = checkedAngles.Count == 0 || checkedAngles.Count == angleChecks.Count;
            foreach (var d in ellData)
            {
                if (useAll) d.ClearSelectedAngles();
                else d.SetSelectedAngles(checkedAngles.Where(d.AnglesOfIncidence.Contains));
            }
            foreach (var d in intData)
                d.SelectedAngles = useAll ? new List<double>() : checkedAngles.Where(d.AnglesOfIncidence.Contains).ToList();
        }

        // Apply the LED selection (full span, minus unticked LEDs; none ticked = all) or the Min/Max range.
        if (isLed)
        {
            var excluded = ledChecks.Where(x => x.Box.IsChecked != true).Select(x => x.Wavelength).ToList();
            if (excluded.Count == ledChecks.Count) excluded.Clear();
            await session.SetAnalysisRangeAsync(fullMin, fullMax, excluded);
            return;
        }

        if (minBox != null && maxBox != null)
        {
            double nMin = minBox.Value, nMax = maxBox.Value;
            if (double.IsFinite(nMin) && double.IsFinite(nMax) && nMax > nMin)
            {
                await session.SetAnalysisRangeAsync(nMin, nMax);
                return;
            }
        }

        // No range change (or no spectral data): still refresh so an angle change is reflected.
        await session.RefreshMeasurementViewAsync();
    }

    private static void DescribeSample(FilmSenseStudio.Data.SampleEntry s, Action<string, string> row)
    {
        if (s.Data != null) DescribeEll(s.Data, row);
        else if (s.Intensity != null) DescribeIntensity(s.Intensity, row);
        if (!string.IsNullOrEmpty(s.FileName)) row("File", s.FileName);
    }

    private static void DescribeEll(FilmSenseStudio.Data.EllipsometryData d, Action<string, string> row)
    {
        // Film Sense (LED) data carries LED lineshapes; everything else is a full spectrum.
        row("Data type", d.LedLineshapes is { Count: > 0 } ? "Standard Ellipsometry" : "Spectroscopic Ellipsometry");
        row("Date collected", d.CollectedDate is { } cd ? cd.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "not recorded in file");
        if (d.Wavelengths is { Length: > 0 } w)
            row("Wavelength", $"{w.Min():0.##}–{w.Max():0.##} nm  ({w.Length} pts)");
        if (d.AnglesOfIncidence is { Count: > 0 } angles)
            row("Angles", string.Join(", ", angles.Select(a => $"{a:0.##}°")));
        bool depol = d.Depolarization != null && d.Depolarization.Any(arr => arr != null && arr.Any(x => x != 0));
        row("Depolarization", depol ? "present" : "none");
    }

    private static void DescribeIntensity(FilmSenseStudio.Data.IntensityData d, Action<string, string> row)
    {
        row("Type", d.Kind.ToString());
        if (d.Wavelengths is { Length: > 0 } w)
            row("Wavelength", $"{w.Min():0.##}–{w.Max():0.##} nm  ({w.Length} pts)");
        if (d.AnglesOfIncidence is { Count: > 0 } angles)
            row("Angles", string.Join(", ", angles.Select(a => $"{a:0.##}°")));
    }

    // ==================================================================
    // "Copy model image": a compact publication-style stack diagram with
    // each layer's parameter values inside its band.
    // ==================================================================

    /// <summary>The × on an active model-option card switches that option off (Tag = its VM property).</summary>
    private void OptionOff_Click(object sender, RoutedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.Tag as string)
        {
            case nameof(LayerStackViewModel.LedCorrection): _vm.LedCorrection = false; break;
            case nameof(LayerStackViewModel.NonUniformityEnabled): _vm.NonUniformityEnabled = false; break;
            case nameof(LayerStackViewModel.AngleSpreadEnabled): _vm.AngleSpreadEnabled = false; break;
            case nameof(LayerStackViewModel.BacksideReflection): _vm.BacksideReflection = false; break;
            case nameof(LayerStackViewModel.IncludeDepolarization): _vm.IncludeDepolarization = false; break;
            case nameof(LayerStackViewModel.AngleOffsetEnabled): _vm.AngleOffsetEnabled = false; break;
            case nameof(LayerStackViewModel.DeltaOffsetEnabled): _vm.DeltaOffsetEnabled = false; break;
            case nameof(LayerStackViewModel.ShowMsaTable): _vm.ShowMsaTable = false; break;
        }
    }

    // ---- A layer's thickness on its row (and the roughness slot): as a parameter ----------------------------
    // Click it for its settings (value, fit bounds, MSA, coupling), as a parameter; right-click fits it or not;
    // Shift+wheel over the row nudges it.

    private async void ThicknessText_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        try
        {
            if (sender is not FrameworkElement { DataContext: LayerRowViewModel row } fe || !row.ShowThickness) return;
            // Handling the tap stops the list from selecting the row, so select it here.
            _vm.SelectedRow = row;
            e.Handled = true;
            if (!row.ThicknessNotCoupled) ShowCouplingFlyout(fe, (row.ThicknessParam, row.ApplyEdited));   // change or unlink the coupling
            else await EditParameterAsync(row.ThicknessParam, row.ApplyEdited, "nm", fe);
        }
        catch (Exception ex) { Services.AppLog.Error("Opening the thickness settings failed", ex); }
    }

    // ---- rename a layer in place: double-click its name, or the layer menu's "Rename layer" ----

    private bool _inlineNameCancel;

    private void LayerName_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LayerRowViewModel row } && BeginRename(row)) e.Handled = true;
    }

    /// <summary>Swaps the row's name for an edit box (Enter or clicking away commits, Esc cancels).</summary>
    private bool BeginRename(LayerRowViewModel row)
    {
        if (RowElement(row) is not { } root
            || root.FindName("LayerNameBox") is not TextBox box || root.FindName("LayerLabel") is not FrameworkElement label)
            return false;
        _vm.SelectedRow = row;
        _inlineNameCancel = false;
        box.Text = row.Name;
        label.Visibility = Visibility.Collapsed;
        box.Visibility = Visibility.Visible;
        box.Focus(FocusState.Programmatic);
        box.SelectAll();
        return true;
    }

    private void InlineName_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape) _inlineNameCancel = true;
        if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Escape)) return;
        e.Handled = true;
        FinishRename((TextBox)sender);
    }

    private void InlineName_LostFocus(object sender, RoutedEventArgs e) => FinishRename((TextBox)sender);

    private void FinishRename(TextBox box)
    {
        if (box.Visibility != Visibility.Visible) return;   // already finished (Enter, then focus loss)
        box.Visibility = Visibility.Collapsed;
        if (box.Parent is Panel p && p.Children.OfType<StackPanel>().FirstOrDefault() is { } label)
            label.Visibility = Visibility.Visible;
        if (!_inlineNameCancel && box.DataContext is LayerRowViewModel row)
            _vm.RenameLayer(row, box.Text);
    }

    private Microsoft.UI.Xaml.Input.PointerEventHandler _rowWheelHandler;

    /// <summary>Attach the row wheel handler with handledEventsToo so the list's ScrollViewer cannot swallow it.</summary>
    private void LayerRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not UIElement el) return;
        _rowWheelHandler ??= LayerRow_PointerWheelChanged;
        el.RemoveHandler(UIElement.PointerWheelChangedEvent, _rowWheelHandler);
        el.AddHandler(UIElement.PointerWheelChangedEvent, _rowWheelHandler, handledEventsToo: true);
    }

    /// <summary>
    /// Shift+wheel over a layer row (or the roughness slot) nudges that layer's thickness in nm, whatever unit it is
    /// shown in: Shift 10 nm, Ctrl+Shift 1 nm, Alt+Shift 100 nm (scaled by the scroll-sensitivity setting), never below
    /// 0. It doesn't select the row: the parameters opening under it would move the rows under the pointer, and the
    /// next notches would change something else. The substrate (mm thick) isn't nudged. A plain wheel keeps scrolling.
    /// </summary>
    private void LayerRow_PointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var row = fe.DataContext as LayerRowViewModel ?? (fe.DataContext as LayerStackViewModel)?.RoughnessRow;
        if (row is not { ShowThickness: true, ThicknessNotCoupled: true, IsSubstrate: false }) return;

        var mods = e.KeyModifiers;
        if (StepMultiplier(
                (mods & Windows.System.VirtualKeyModifiers.Shift) != 0,
                (mods & Windows.System.VirtualKeyModifiers.Control) != 0,
                (mods & Windows.System.VirtualKeyModifiers.Menu) != 0) is not double mult)
            return;

        int delta = e.GetCurrentPoint(fe).Properties.MouseWheelDelta;
        if (delta == 0) return;

        const double stepNm = 1.0;   // the thickness box's SmallChange, in nm
        double nm = row.ThicknessParam.Value + Math.Sign(delta) * mult * stepNm * Services.ScrollSensitivity.Multiplier;
        row.ThicknessValue = Services.UnitConverter.ThicknessToDisplay(Math.Max(0, nm));
        e.Handled = true;
    }

    /// <summary>Clicking the roughness slot above the stack selects the roughness layer for editing.</summary>
    private void RoughnessSlot_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => _vm.SelectRoughness();

    private async void CopyModelImage_Click(object sender, RoutedEventArgs e)
        => await CopyModelImageAsync();

    private async void ExportReport_Click(object sender, RoutedEventArgs e) => await ReportDialog.ShowForAsync(XamlRoot);

    /// <summary>Renders the model stack off-screen at 3x (crisp text), flattens onto white, and
    /// puts the PNG on the clipboard.</summary>
    private async Task CopyModelImageAsync()
    {
        if (Content is not Grid rootGrid) return;
        var model = Services.AppServices.Analysis.Model;
        if (model?.Layers is not { Count: > 0 }) return;

        const double S = 3;
        var visual = BuildModelStackVisual(model, S);
        var host = new Canvas
        {
            Width = 0,
            Height = 0,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        host.Children.Add(visual);
        rootGrid.Children.Add(host);

        try
        {
            UpdateLayout();
            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(visual);
            var pixels = (await rtb.GetPixelsAsync()).ToArray();

            // Premultiplied BGRA over opaque white (clipboard DIB conversions hate alpha).
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int inv = 255 - pixels[i + 3];
                pixels[i] = (byte)Math.Min(255, pixels[i] + inv);
                pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] + inv);
                pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] + inv);
                pixels[i + 3] = 255;
            }

            var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, 96 * S, 96 * S, pixels);
            await encoder.FlushAsync();
            stream.Seek(0);

            var dp = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            dp.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(dp);
        }
        catch
        {
            // Ignore copy failures.
        }
        finally
        {
            host.Children.Clear();
            rootGrid.Children.Remove(host);
        }
    }

    /// <summary>The stack diagram, styled like the app's own layer list: a rounded left color
    /// stripe per layer, name + thickness on the first line, then one compact line per parameter
    /// GROUP (oscillators each get their own line; the gradient gets its own line). Fitted
    /// VALUES render in FilmSense red + semibold — no asterisks.</summary>
    private static FrameworkElement BuildModelStackVisual(ModelObject model, double s)
    {
        var fsFont = new FontFamily("ms-appx:///Assets/Fonts/FilmSense-LightStandard.ttf#FilmSense Light");
        // Parameter listings use the narrower Google Sans (FilmSense Light is too wide for
        // dense number rows); layer names keep FilmSense Light.
        var paramFont = new FontFamily("ms-appx:///Assets/Fonts/GoogleSansFlex_24pt-Regular.ttf#Google Sans Flex 24pt");
        var ink = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 26, 26, 26));
        var dim = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 110, 110, 110));
        var fitRed = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xA6, 0x19, 0x2E));
        var divider = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 226, 226, 226));

        static Windows.UI.Color StripeColor(string? hex)
        {
            try
            {
                hex = (hex ?? "#6E7681").TrimStart('#');
                if (hex.Length == 8) hex = hex.Substring(2);
                return Windows.UI.Color.FromArgb(255,
                    Convert.ToByte(hex.Substring(0, 2), 16),
                    Convert.ToByte(hex.Substring(2, 2), 16),
                    Convert.ToByte(hex.Substring(4, 2), 16));
            }
            catch
            {
                return Windows.UI.Color.FromArgb(255, 110, 118, 129);
            }
        }

        Run ValueRun(ModelStackLines.StackItem item) => new()
        {
            Text = item.Value,
            Foreground = item.Fit ? fitRed : ink,
            FontWeight = item.Fit ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };

        TextBlock MakeParamLine(ModelStackLines.StackLine line)
        {
            var tb = new TextBlock
            {
                FontSize = 10.5 * s,
                FontFamily = paramFont,
                Foreground = ink,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1.5 * s, 0, 0),
            };
            if (line.Prefix.Length > 0)
                tb.Inlines.Add(new Run { Text = $"{line.Prefix}:  ", Foreground = dim });
            for (int i = 0; i < line.Items.Count; i++)
            {
                tb.Inlines.Add(new Run { Text = $"{line.Items[i].Name} = " });
                tb.Inlines.Add(ValueRun(line.Items[i]));
                if (i < line.Items.Count - 1) tb.Inlines.Add(new Run { Text = ",  " });
            }

            if (!string.IsNullOrEmpty(line.Plain))
            {
                if (line.Items.Count > 0) tb.Inlines.Add(new Run { Text = ",  " });
                tb.Inlines.Add(new Run { Text = line.Plain, Foreground = dim });
            }

            return tb;
        }

        // The Options "Decimal places" setting dictates the precision here (as significant digits: see ModelStackLines).
        var layers = ModelStackLines.Build(model, Services.UnitSettings.Current.Decimals);

        var stack = new StackPanel { Width = 470 * s };
        for (int li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];

            var row = new Grid { ColumnSpacing = 10 * s };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stripe = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = 6 * s,
                RadiusX = 2 * s,
                RadiusY = 2 * s,
                Fill = new SolidColorBrush(StripeColor(layer.ColorHex)),
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            row.Children.Add(stripe);

            var content = new StackPanel();
            var title = new TextBlock
            {
                FontSize = 13 * s,
                FontFamily = fsFont,
                Foreground = ink,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            title.Inlines.Add(new Run { Text = $"{layer.Subtitle}  ·  ", Foreground = dim, FontSize = 11 * s });
            title.Inlines.Add(new Run { Text = layer.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            content.Children.Add(title);

            foreach (var line in layer.Lines)
                content.Children.Add(MakeParamLine(line));

            Grid.SetColumn(content, 1);
            row.Children.Add(content);

            if (layer.Thickness is { } th)
            {
                var dText = new TextBlock
                {
                    FontSize = 13 * s,
                    FontFamily = fsFont,
                    Foreground = ink,
                    VerticalAlignment = VerticalAlignment.Top,
                };
                dText.Inlines.Add(new Run { Text = "d = " });
                dText.Inlines.Add(ValueRun(th));
                dText.Inlines.Add(new Run { Text = " nm" });
                Grid.SetColumn(dText, 2);
                row.Children.Add(dText);
            }

            stack.Children.Add(new Border
            {
                Padding = new Thickness(10 * s, 7 * s, 10 * s, 7 * s),
                BorderBrush = divider,
                BorderThickness = new Thickness(0, 0, 0, li < layers.Count - 1 ? 1 * s : 0),
                Child = row,
            });
        }

        return new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 205, 205, 205)),
            BorderThickness = new Thickness(1 * s),
            CornerRadius = new CornerRadius(6 * s),
            Padding = new Thickness(8 * s),
            Child = stack,
        };
    }

    private void Layer_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not LayerRowViewModel row) return;
        ShowMenu(BuildLayerContextMenu(row), fe, args);
    }

    /// <summary>Builds the layer right-click menu. Shared by the context-request handler and the
    /// tutorial's save-layer showcase, so the tutorial always demonstrates the REAL menu.</summary>
    private MenuFlyout BuildLayerContextMenu(LayerRowViewModel row)
    {
        var menu = new MenuFlyout();

        // Keep open: its parameters stay open while other layers are selected (also Shift+click on the layer).
        var keepOpen = new ToggleMenuFlyoutItem { Text = "Keep open", IsChecked = row.KeepOpen };
        ToolTipService.SetToolTip(keepOpen, "Keep this layer's parameters open while others are selected (Shift+click a layer does the same)");
        keepOpen.Click += (_, _) => _vm.ToggleKeepOpen(row);
        menu.Items.Add(keepOpen);

        // Rename: the in-place name box opens once the menu has closed (the menu returns focus to the list
        // as it closes, which would otherwise end the edit straight away).
        bool renameRequested = false;
        var rename = new MenuFlyoutItem { Text = "Rename layer", Icon = new FontIcon { Glyph = "" } };
        rename.Click += (_, _) => renameRequested = true;
        menu.Closed += (_, _) => { if (renameRequested) DispatcherQueue.TryEnqueue(() => BeginRename(row)); };
        menu.Items.Add(rename);

        menu.Items.Add(new MenuFlyoutSeparator());

        // Overlay this layer's optical constants on the n/k plot for comparison (and clear all overlays).
        // Added first so every layer (including Void/EMA roughness, which has no anisotropy/gradient
        // toggle) still gets these items. The overlay takes front-stack layers only: off for a backside film.
        var addCompare = new MenuFlyoutItem { Text = "Add optical properties to plot", Icon = new FontIcon { Glyph = "" }, IsEnabled = !row.IsBackside };
        addCompare.Click += (_, _) => _vm.AddNkComparison(row);
        menu.Items.Add(addCompare);

        var clearCompare = new MenuFlyoutItem { Text = "Clear optical comparison", Icon = new FontIcon { Glyph = "" } };
        clearCompare.Click += (_, _) => _vm.ClearNkComparison();
        menu.Items.Add(clearCompare);

        menu.Items.Add(new MenuFlyoutSeparator());

        // Save this layer's material to a file (re-loadable via the "from File" material kind), either
        // parameterized (the dispersion model) or tabulated (n,k sampled on a wavelength grid).
        var saveLayer = new MenuFlyoutItem { Text = "Save layer...", Icon = new FontIcon { Glyph = "" } };
        saveLayer.Click += async (_, _) =>
        {
            Services.AppServices.Tutorials.NotifySaveLayerInvoked();
            await SaveLayerAsync(row);
        };
        menu.Items.Add(saveLayer);
        // While the menu is open, the tutorial's showcase step points its arrow at the real item.
        TutorialTargetRegistry.Current.Register(TutorialTargetIds.AnalysisSaveLayerItem, saveLayer);
        menu.Closed += (_, _) => TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.AnalysisSaveLayerItem, saveLayer);

        menu.Items.Add(new MenuFlyoutSeparator());

        // Move between the front and the back of the substrate (Shift+drag below the substrate does the same).
        if (Services.AppServices.Analysis.Model is { } stack && !row.IsSubstrate && !row.IsRoughnessRow)
        {
            bool back = stack.BacksideLayers.Contains(row.Layer);
            var move = new MenuFlyoutItem
            {
                Text = back ? "Move to the front of the substrate" : "Move to the back of the substrate",
                Icon = new FontIcon { Glyph = back ? "\ue74a" : "\ue74b" },
            };
            ToolTipService.SetToolTip(move, back
                ? "The film goes on the substrate's front, directly on the substrate."
                : "The film goes on the substrate's back side (outermost); backside reflection is switched on. Couplings to and from it stay.");
            move.Click += (_, _) => { if (back) _vm.MoveLayerToFront(row); else _vm.MoveLayerToBack(row); };
            menu.Items.Add(move);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        // Couple this layer's OPTICAL CONSTANTS wholesale to another layer (whole-layer coupling: n,k
        // always mirror the target, so only the target's dispersion is fit) \u2014 or detach an existing one.
        // Layers are listed in combined order: the front stack from the substrate up, then the backside films.
        var model = Services.AppServices.Analysis.Model;
        var modelLayers = model?.Layers.Concat(model.BacksideLayers).ToList();
        string Label(int t) => LayerFactory.DisplayLabel(model!, t);
        int selfIdx = modelLayers?.IndexOf(row.Layer) ?? -1;
        if (row.Layer.Material is CoupledModel cmHere)
        {
            string tName = modelLayers != null && cmHere.TargetSampleIndex < 0 && cmHere.TargetLayerIndex >= 0 && cmHere.TargetLayerIndex < modelLayers.Count
                ? modelLayers[cmHere.TargetLayerIndex].Name
                : $"layer {cmHere.TargetLayerIndex}";
            var detach = new MenuFlyoutItem
            {
                Text = $"Detach coupling (copy '{tName}' material)",
                Icon = new FontIcon { Glyph = "\uE8C8" },
            };
            detach.Click += (_, _) => _vm.DetachCoupledLayer(row);
            menu.Items.Add(detach);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        else if (selfIdx >= 0 && modelLayers != null && row.Layer.Material is not EMAModel)
        {
            var coupleSub = new MenuFlyoutSubItem
            {
                Text = "Couple optical constants to layer",
                Icon = new FontIcon { Glyph = "\uE71B" },
            };

            // OTHER SAMPLES first (MSA): any of their layers can be mirrored (the target model computes
            // independently, so there is no stack-order constraint for cross-sample coupling).
            var session = Services.AppServices.Analysis;
            if (session.IsMultiSample)
            {
                var samples = session.Store.Samples;
                int active = session.Store.ActiveSampleIndex;
                for (int si = 0; si < samples.Count; si++)
                {
                    if (si == active || samples[si].Model == null) continue;
                    var sLayers = samples[si].Model.Layers;
                    var sampleSub = new MenuFlyoutSubItem { Text = $"Sample: {samples[si].Label}" };
                    for (int t = 0; t < sLayers.Count; t++)
                    {
                        var target = sLayers[t];
                        if (target.Material is EMAModel or VoidModel or CoupledModel) continue;
                        var item = new MenuFlyoutItem { Text = LayerFactory.DisplayLabel(samples[si].Model, t) };
                        int tt = t, ssi = si;
                        item.Click += (_, _) => _vm.CoupleLayerToSample(row, ssi, tt);
                        sampleSub.Items.Add(item);
                    }
                    if (sampleSub.Items.Count > 0) coupleSub.Items.Add(sampleSub);
                }
                if (coupleSub.Items.Count > 0) coupleSub.Items.Add(new MenuFlyoutSeparator());
            }

            // Any other layer of the own model, above or below, front or back, in layer-number order.
            foreach (int t in Enumerable.Range(0, modelLayers.Count).OrderBy(i => LayerFactory.DisplayNumber(model!, i)))
            {
                if (t == selfIdx) continue;
                var target = modelLayers[t];
                if (target.Material is EMAModel or VoidModel or CoupledModel) continue;   // not meaningful masters
                var item = new MenuFlyoutItem { Text = Label(t) };
                int tt = t;
                item.Click += (_, _) => _vm.CoupleLayerTo(row, tt);
                coupleSub.Items.Add(item);
            }

            if (coupleSub.Items.Count > 0 && coupleSub.Items[coupleSub.Items.Count - 1] is MenuFlyoutSeparator)
                coupleSub.Items.RemoveAt(coupleSub.Items.Count - 1);   // no own-layer candidates: drop trailing separator
            if (coupleSub.Items.Count > 0)
            {
                menu.Items.Add(coupleSub);
                menu.Items.Add(new MenuFlyoutSeparator());
            }
        }

        MenuFlyoutItem? toggle = null;
        if (row.IsUniaxial)
            toggle = new MenuFlyoutItem { Text = "Make isotropic", Icon = new FontIcon { Glyph = "\uE8B9" } };
        else if (row.CanAddAnisotropy)
            toggle = new MenuFlyoutItem { Text = "Add uniaxial anisotropy", Icon = new FontIcon { Glyph = "\uE8B9" } };

        if (toggle != null)
        {
            toggle.Click += (_, _) => _vm.ToggleAnisotropy(row);
            menu.Items.Add(toggle);
        }

        MenuFlyoutItem? gradient = null;
        if (row.IsGraded)
            gradient = new MenuFlyoutItem { Text = "Remove index gradient", Icon = new FontIcon { Glyph = "\uE9E9" } };
        else if (row.CanAddGradient)
            gradient = new MenuFlyoutItem { Text = "Add index gradient", Icon = new FontIcon { Glyph = "\uE9E9" } };

        if (gradient != null)
        {
            gradient.Click += (_, _) => _vm.ToggleGradient(row);
            menu.Items.Add(gradient);
        }

        if (row.IsEmaFilm && row.Layer.Material is EMAModel emaFilm)
        {
            var meth = new MenuFlyoutSubItem { Text = "EMA method" };
            foreach (var it in MakeEmaMethodItems(row, emaFilm))
                meth.Items.Add(it);
            menu.Items.Add(meth);

            var unwrap = new MenuFlyoutItem { Text = "Remove EMA", Icon = new FontIcon { Glyph = "\uE74D" } };
            unwrap.Click += (_, _) => _vm.UnwrapEma(row);
            menu.Items.Add(unwrap);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        else if (row.Layer.Material is not (EMAModel or VoidModel or UniaxialModel or GradedModel or CoupledModel))
        {
            // Wrap this layer's material as constituent 1 of a new effective-medium mix.
            var wrap = new MenuFlyoutItem { Text = "Create EMA" };
            wrap.Click += (_, _) => _vm.WrapLayerInEma(row);
            menu.Items.Add(wrap);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (toggle == null && gradient == null)
        {
            // Void / EMA roughness: neither anisotropy nor gradient (nor extraction) applies. Still show
            // the comparison items added above, just not the model-building items below.
            return menu;
        }

        // For an anisotropic package, allow each direction (XY / Z) to use a different material.
        if (row.IsUniaxial)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(MakeDirectionSubmenu(row, "Set ordinary (XY) material", isZ: false));
            if (!row.DifferenceMode)
                menu.Items.Add(MakeDirectionSubmenu(row, "Set extraordinary (Z) material", isZ: true));
        }

        // n,k extraction: exactly two entries, both at the top level (front-stack layers only: off for a backside film).
        //   Automatic dispersion model = the full automated B-spline pipeline (transparent Cauchy anchor ->
        //   KK B-spline -> auto-oscillator -> fit -> try alternate models).
        //   Raw NK Fit = the point-by-point inversion alone, no oscillator stage.
        // The older extraction variants (per-wavelength pipeline, misfit refine, B-spline convert)
        // remain in the view-model but are no longer surfaced here.
        // Build dispersion model = the oscillator editor on a new model (by hand; any layer).
        menu.Items.Add(new MenuFlyoutSeparator());

        var createDispersion = new MenuFlyoutItem
        {
            Text = "Automatic dispersion model (B-spline)...",
            Icon = new FontIcon { Glyph = "\uE9D9" },
            IsEnabled = _vm.CanPointByPoint && !row.IsBackside,
        };
        createDispersion.Click += async (_, _) =>
        {
            var dlg = new GaussianExtractDialog { XamlRoot = XamlRoot };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary && dlg.TryGetSpacing(out double spacing))
                await _vm.RunBSplineExtractionAsync(row, spacing);
        };
        menu.Items.Add(createDispersion);

        var rawNk = new MenuFlyoutItem { Text = "Raw NK Fit", IsEnabled = _vm.CanPointByPoint && !row.IsBackside };
        rawNk.Click += async (_, _) => await _vm.ExtractNkAsync(row);
        menu.Items.Add(rawNk);

        menu.Items.Add(new MenuFlyoutSeparator());
        var createDisp = new MenuFlyoutItem
        {
            Text = "Build dispersion model (oscillator editor)...",
            Icon = new FontIcon { Glyph = "\uE943" },
        };
        createDisp.Click += async (_, _) => await OpenOscillatorEditorAsync(row, createFresh: true);
        menu.Items.Add(createDisp);

        return menu;
    }

    /// <summary>Shows a context flyout at the request position (or anchored to the element) and marks the
    /// event handled.</summary>
    private static void ShowMenu(MenuFlyout menu, FrameworkElement fe, ContextRequestedEventArgs args)
    {
        if (args.TryGetPosition(fe, out var pos)) menu.ShowAt(fe, pos);
        else menu.ShowAt(fe);
        args.Handled = true;
    }

    // Left-click an anisotropic arm header ("Cauchy XY"/"Cauchy Z") to set that direction's material.
    internal void ArmHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ParamGroupViewModel grp || grp.Owner == null) return;

        if (grp.IsEmaMix)
        {
            // The "EMA (method)" header picks the mixing rule.
            var menu = new MenuFlyout();
            if (grp.Owner.Layer.Material is EMAModel emaMix)
                foreach (var it in MakeEmaMethodItems(grp.Owner, emaMix))
                    menu.Items.Add(it);
            menu.ShowAt(fe);
            return;
        }

        if (grp.IsGradient)
        {
            // The "Gradient: <type>" header picks Linear vs Standard (EMA void) and,
            // for Standard, the depth profile.
            var menu = new MenuFlyout();
            if (grp.Owner.Layer.Material is GradedModel gradedMat)
                foreach (var it in MakeGradeTypeItems(grp.Owner, gradedMat))
                    menu.Items.Add(it);
            menu.ShowAt(fe);
            return;
        }

        var owner = grp.Owner;
        Flyout picker;

        if (grp.EmaIndex >= 0)
        {
            int emaIdx = grp.EmaIndex;
            int OwnIndex() => Services.AppServices.Analysis.Model is { } m ? m.Layers.Concat(m.BacksideLayers).ToList().IndexOf(owner.Layer) : -1;

            var voidBtn = MakePickerItemButton("Void (n = 1)");
            var coupleBtn = MakePickerItemButton("Coupled to layer...");

            picker = CreateMaterialPickerFlyout(async m =>
            {
                if (m.Material is EMAModel) return;   // no EMA nested inside a slot
                if (m.Material is CoupledModel)
                {
                    // The library's "Coupled" function: one question only — which layer.
                    int t = await PickLayerAsync(OwnIndex());
                    if (t >= 0) _vm.SetEmaConstituentCoupled(owner, emaIdx, t);
                    return;
                }

                _vm.SetEmaConstituentMaterial(owner, m.Material, emaIdx, m.Label);
                await Task.CompletedTask;
            }, voidBtn, coupleBtn);

            voidBtn.Click += (_, _) =>
            {
                picker.Hide();
                _vm.SetEmaConstituentVoid(owner, emaIdx);
            };
            coupleBtn.Click += async (_, _) =>
            {
                picker.Hide();
                int t = await PickLayerAsync(OwnIndex());
                if (t >= 0) _vm.SetEmaConstituentCoupled(owner, emaIdx, t);
            };
        }
        else
        {
            bool isZ = grp.IsZ;
            picker = CreateMaterialPickerFlyout(async m =>
            {
                if (m.Material is EMAModel or CoupledModel) return;   // unsupported inside an arm
                _vm.SetUniaxialDirectionMaterial(owner, m.Material, isZ);
                await Task.CompletedTask;
            });
        }

        picker.ShowAt(fe);
    }

    private bool _roughApproachSyncing;

    /// <summary>The roughness layer's Thickness approach box, in its in-place parameters while they are open.</summary>
    private ComboBox? _roughApproachCombo;

    internal void RoughApproachCombo_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox box) return;
        _roughApproachCombo = box;
        box.Unloaded += (_, _) => { if (ReferenceEquals(_roughApproachCombo, box)) _roughApproachCombo = null; };
        SyncRoughApproachCombo();
    }

    private void SyncRoughApproachCombo()
    {
        if (_roughApproachCombo is not { } box) return;
        _roughApproachSyncing = true;
        var model = Services.AppServices.Analysis.Model;
        bool steal = model?.RoughnessStealingEnabled ?? Services.AnalysisSettings.Current.RoughnessStealing;
        box.SelectedIndex = steal ? 1 : 0;
        _roughApproachSyncing = false;
    }

    /// <summary>The user changed the roughness Thickness Approach: apply it now, then offer to
    /// remember it as the default (otherwise per-dataset auto-selection continues).</summary>
    internal async void RoughApproach_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_roughApproachSyncing || sender is not ComboBox { SelectedIndex: >= 0 } box) return;
        bool steal = box.SelectedIndex == 1;
        var model = Services.AppServices.Analysis.Model;
        if (model == null || model.RoughnessStealingEnabled == steal) return;

        model.RoughnessStealingEnabled = steal;   // per-model: saved with the project
        _ = Services.AppServices.Analysis.GenerateAsync();

        var dlg = new ContentDialog
        {
            Title = "Make this the default?",
            Content = $"Use the {(steal ? "Stealing" : "Standard")} thickness approach for future data too?\n\n"
                    + "Otherwise the app keeps choosing automatically: Standard for FS-4/FS-8 LED data, "
                    + "Stealing for full-spectrum data. Saved projects always keep the approach they were saved with.",
            PrimaryButtonText = "Make default",
            CloseButtonText = "Just this time",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
            Services.AnalysisSettings.Current.RoughnessStealingUserDefault = steal ? "Stealing" : "Standard";
    }

    private void OnModelChangedSyncRough(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(SyncRoughApproachCombo);

    internal void GroupCollapse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ParamGroupViewModel grp })
            grp.IsExpanded = !grp.IsExpanded;
    }

    internal void OscillatorEye_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ParamGroupViewModel grp })
            _vm.ToggleOscillator(grp);
    }

    internal void OscillatorDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ParamGroupViewModel grp })
            _vm.DeleteOscillator(grp);
    }

    /// <summary>The ε₂ header's Add: pick the oscillator kind; it is added at 3 eV (edit its values, or drag it in
    /// Edit dispersion).</summary>
    internal void AddOscillator_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ParamGroupViewModel { Owner: { } row } } fe) return;
        var menu = new MenuFlyout();
        foreach (var (kind, text) in new[]
                 {
                     (Model.Oscillators.OscillatorType.Gaussian, "Gaussian"),
                     (Model.Oscillators.OscillatorType.TaucLorentz, "Tauc-Lorentz"),
                     (Model.Oscillators.OscillatorType.Lorentz, "Lorentz"),
                     (Model.Oscillators.OscillatorType.Drude, "Drude (free carriers)"),
                 })
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => _vm.AddOscillator(row, kind);
            menu.Items.Add(item);
        }
        menu.ShowAt(fe);
    }

    /// <summary>"Plot profile": the Standard gradient's percent index change vs depth in the
    /// film (z = 0 at the film BOTTOM), with the slice staircase the transfer-matrix core
    /// actually uses, next to a cross-section sketch shaded by the same profile.</summary>
    internal async void GradientPlotProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ParamGroupViewModel grp
            || grp.Owner?.Layer is not { } layer || layer.Material is not GradedModel graded)
        {
            return;
        }

        double thick = Math.Max(1e-6, layer.Thickness?.Value ?? 0.0);
        int slices = graded.SliceCount;

        // Smooth profile, bottom-up: z = 0 at the film bottom, z = thickness at the top.
        const int NPts = 201;
        var xs = new double[NPts];
        var ys = new double[NPts];
        for (int i = 0; i < NPts; i++)
        {
            double z = thick * i / (NPts - 1);
            xs[i] = z;
            ys[i] = graded.PercentAtDepthFraction(1.0 - z / thick);
        }

        // Slice staircase (what the model computes with), bottom slice first for ascending z.
        var sx = new List<double>();
        var sy = new List<double>();
        for (int j = slices - 1; j >= 0; j--)
        {
            double pct = graded.SlicePercent(j, slices);
            sx.Add(thick * (slices - 1 - j) / slices); sy.Add(pct);
            sx.Add(thick * (slices - j) / slices); sy.Add(pct);
        }

        var fsRed = Windows.UI.Color.FromArgb(255, 0xA6, 0x19, 0x2E);
        var fsGold = Windows.UI.Color.FromArgb(255, 0xD4, 0xAF, 0x37);
        var series = new List<Controls.PlotSeries>
        {
            new()
            {
                X = sx.ToArray(), Y = sy.ToArray(), Name = $"Slices ({slices})",
                Color = fsGold, Thickness = 1.6, IsDashed = true,
                YAxisId = "Primary", YAxisLabel = "Index change [%]",
            },
            new()
            {
                X = xs, Y = ys, Name = "Profile",
                Color = fsRed, Thickness = 2.4,
                YAxisId = "Primary", YAxisLabel = "Index change [%]",
            },
        };

        var plot = new Controls.ScatterPlot { Width = 540, Height = 360, ShowLegend = true };
        plot.SetSeriesAndRedraw(series, "Depth from bottom [nm]", $"Gradient profile ({ViewModels.LayerRowViewModel.ProfileLabel(graded.Profile)})");

        var content = new Grid { ColumnSpacing = 16 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(BuildGradientCrossSection(graded, layer.Name));
        Grid.SetColumn((FrameworkElement)content.Children[0], 0);
        content.Children.Add(plot);
        Grid.SetColumn(plot, 1);

        var dlg = new ContentDialog
        {
            Title = $"Gradient profile - {layer.Name}",
            Content = content,
            CloseButtonText = "Close",
            XamlRoot = XamlRoot,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 900.0;
        await dlg.ShowAsync();
    }

    /// <summary>A small cross-section sketch — ambient / film / substrate — with the film band
    /// shaded by the gradient profile (darker = higher index) and the depth axis marked with
    /// z = 0 at the film bottom, so the plot's meaning is obvious at a glance.</summary>
    private static FrameworkElement BuildGradientCrossSection(GradedModel graded, string layerName)
    {
        static Windows.UI.Color Lerp(Windows.UI.Color a, Windows.UI.Color b, double t)
        {
            t = Math.Clamp(t, 0, 1);
            return Windows.UI.Color.FromArgb(255,
                (byte)(a.R + (b.R - a.R) * t),
                (byte)(a.G + (b.G - a.G) * t),
                (byte)(a.B + (b.B - a.B) * t));
        }

        // Map the profile's % range onto pale-to-deep FS red: darker = higher index.
        var pale = Windows.UI.Color.FromArgb(255, 0xF2, 0xD5, 0xDA);
        var deep = Windows.UI.Color.FromArgb(255, 0x7A, 0x12, 0x22);
        double pMin = double.MaxValue, pMax = double.MinValue;
        for (int i = 0; i <= 16; i++)
        {
            double p = graded.PercentAtDepthFraction(i / 16.0);
            pMin = Math.Min(pMin, p); pMax = Math.Max(pMax, p);
        }

        double span = Math.Max(1e-9, pMax - pMin);
        var fill = new Microsoft.UI.Xaml.Media.LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0.5, 0),
            EndPoint = new Windows.Foundation.Point(0.5, 1),
        };
        for (int i = 0; i <= 8; i++)
        {
            double x = i / 8.0;   // depth fraction from the TOP = rectangle offset
            double p = graded.PercentAtDepthFraction(x);
            fill.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop
            {
                Offset = x,
                Color = Lerp(pale, deep, (p - pMin) / span),
            });
        }

        var gray = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9A, 0x9A, 0x9A));
        static TextBlock Label(string text, double size = 11) => new()
        {
            Text = text, FontSize = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Border Band(double height, Microsoft.UI.Xaml.Media.Brush brush, string caption) => new()
        {
            Height = height, Width = 120,
            Background = brush,
            BorderBrush = gray, BorderThickness = new Thickness(1),
            Child = Label(caption),
        };

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Band(30, new SolidColorBrush(Windows.UI.Color.FromArgb(20, 128, 128, 128)), "Ambient"));
        stack.Children.Add(Band(130, fill, layerName ?? "Film"));
        stack.Children.Add(Band(30, new SolidColorBrush(Windows.UI.Color.FromArgb(70, 128, 128, 128)), "Substrate"));

        // Depth annotations beside the film band: z = d at the top interface, z = 0 at the bottom.
        var marks = new Grid { Margin = new Thickness(6, 30, 0, 30), Height = 130, VerticalAlignment = VerticalAlignment.Center };
        var zTop = new TextBlock { Text = "z = d (top)", FontSize = 10, VerticalAlignment = VerticalAlignment.Top, Opacity = 0.75 };
        var zArrow = new TextBlock { Text = "↑", FontSize = 14, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Opacity = 0.75 };
        var zBot = new TextBlock { Text = "z = 0 (bottom)", FontSize = 10, VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0.75 };
        marks.Children.Add(zTop);
        marks.Children.Add(zArrow);
        marks.Children.Add(zBot);

        var root = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        root.Children.Add(stack);
        root.Children.Add(marks);
        return root;
    }

    /// <summary>Checkable Linear / Standard items for a graded layer's "Gradient" header
    /// (the Standard depth-profile Shape combo sits inline with the % parameters).</summary>
    private List<MenuFlyoutItemBase> MakeGradeTypeItems(LayerRowViewModel row, GradedModel graded)
    {
        var items = new List<MenuFlyoutItemBase>();

        var linear = new ToggleMenuFlyoutItem
        {
            Text = "Linear",
            IsChecked = graded.Type == GradeType.Linear,
        };
        ToolTipService.SetToolTip(linear, "The index scales linearly with depth, symmetric about the average: +%Inhomog/2 at the top, −%Inhomog/2 at the bottom.");
        linear.Click += (_, _) => _vm.SetGradientType(row, GradeType.Linear);
        items.Add(linear);

        var standard = new ToggleMenuFlyoutItem
        {
            Text = "Standard",
            IsChecked = graded.Type == GradeType.Standard,
        };
        ToolTipService.SetToolTip(standard, "The index changes independently at the top and bottom interfaces (Top % / Bottom %), following the selected Shape between them.");
        standard.Click += (_, _) => _vm.SetGradientType(row, GradeType.Standard);
        items.Add(standard);

        return items;
    }

    /// <summary>Checkable Bruggeman / Maxwell-Garnett / Linear items for an EMA film.</summary>
    private List<MenuFlyoutItemBase> MakeEmaMethodItems(LayerRowViewModel row, EMAModel ema)
    {
        var items = new List<MenuFlyoutItemBase>();
        foreach (var (method, label) in new[]
        {
            (EMAMethod.Bruggeman, "Bruggeman"),
            (EMAMethod.MaxwellGarnett, "Maxwell-Garnett"),
            (EMAMethod.Linear, "Linear"),
        })
        {
            var it = new ToggleMenuFlyoutItem { Text = label, IsChecked = ema.Method == method };
            it.Click += (_, _) => _vm.SetEmaMethod(row, method);
            items.Add(it);
        }

        return items;
    }

    // Right-click an anisotropic arm header to graph just that direction's optical properties.
    internal void ArmHeader_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ParamGroupViewModel grp || grp.Owner == null) return;

        var menu = new MenuFlyout();
        if (grp.IsGradient)
        {
            // Right-click on the gradient header offers the same type/profile picker as left-click.
            if (grp.Owner.Layer.Material is GradedModel gradedMat)
                foreach (var it in MakeGradeTypeItems(grp.Owner, gradedMat))
                    menu.Items.Add(it);
            if (args.TryGetPosition(fe, out var gpos)) menu.ShowAt(fe, gpos);
            else menu.ShowAt(fe);
            args.Handled = true;
            return;
        }

        // front-stack layers only, as the layer menu's n,k items
        var item = new MenuFlyoutItem { Text = "Graph Optical Properties", Icon = new FontIcon { Glyph = "\uE9D9" }, IsEnabled = !grp.Owner.IsBackside };
        item.Click += (_, _) => _vm.GraphDirectionOpticalProperties(grp.Owner, grp.IsZ);
        menu.Items.Add(item);

        if (args.TryGetPosition(fe, out var pos)) menu.ShowAt(fe, pos);
        else menu.ShowAt(fe);
        args.Handled = true;
    }

    private MenuFlyoutItemBase MakeDirectionSubmenu(LayerRowViewModel row, string text, bool isZ)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) =>
        {
            var picker = CreateMaterialPickerFlyout(async m =>
            {
                if (m.Material is EMAModel or CoupledModel) return;   // unsupported inside an arm
                _vm.SetUniaxialDirectionMaterial(row, m.Material, isZ);
                await Task.CompletedTask;
            });
            picker.ShowAt(AddLayerButton);
        };
        return item;
    }

    // ---- Faster parameter nudging with modifier keys -------------------------------
    // The roll/arrow DIRECTION sets whether the parameter goes up or down; the modifier sets the STEP
    // size (a multiple of the box's SmallChange = 1 nm for thickness, 0.01 for index/oscillator params):
    //   Shift          -> standard step   x10  (10 nm thickness, 0.1 index)
    //   Shift + Ctrl   -> 10x finer        x1  ( 1 nm,           0.01)
    //   Shift + Alt    -> 10x coarser     x100 (100 nm,          1.0)
    // No Shift -> the wheel scrolls the panel / arrows apply the NumberBox's own single step.

    /// <summary>Step size as a multiple of the box's SmallChange, or null when no modifier nudge applies.</summary>
    private static double? StepMultiplier(bool shift, bool ctrl, bool alt)
    {
        if (!shift) return null;     // Shift required to nudge
        if (ctrl) return 1.0;        // Shift+Ctrl: 10x finer
        if (alt) return 100.0;       // Shift+Alt:  10x coarser
        return 10.0;                 // Shift: standard step
    }

    private static bool IsKeyDown(Windows.System.VirtualKey key)
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private static void NudgeNumberBox(NumberBox nb, double steps)
    {
        double small = double.IsNaN(nb.SmallChange) || nb.SmallChange == 0 ? 1.0 : nb.SmallChange;
        double current = double.IsNaN(nb.Value) ? 0.0 : nb.Value;
        // Global "Parameter adjustment" sensitivity (Edit Parameter slider) scales every modifier
        // step equally (Shift / Ctrl+Shift / Alt+Shift), so 1× is the current feel and the slider
        // makes them all finer/coarser together.
        double sens = Services.ScrollSensitivity.Multiplier;
        nb.Value = current + small * steps * sens; // NumberBox clamps to its Minimum/Maximum
    }

    /// <summary>
    /// A NumberBox consumes the mouse wheel itself when it has focus (its built-in step) and marks the
    /// event handled, so a plain XAML PointerWheelChanged handler never runs for the modifier steps - this
    /// is why a click was needed first and the custom decrements appeared dead. Re-attach the handler with
    /// handledEventsToo so it fires regardless of focus / handled state.
    /// </summary>
    private Microsoft.UI.Xaml.Input.PointerEventHandler _stepWheelHandler;

    private void StepNumberBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not NumberBox nb) return;
        _stepWheelHandler ??= StepNumberBox_PointerWheelChanged;
        nb.RemoveHandler(UIElement.PointerWheelChangedEvent, _stepWheelHandler); // avoid double-attach on rebuild
        nb.AddHandler(UIElement.PointerWheelChangedEvent, _stepWheelHandler, handledEventsToo: true);
        ShiftWheel.KeepPlainWheelScrolling(nb);   // and a plain wheel never steps it, focused or not

        string? name = nb.Tag as string ?? (nb.DataContext as ParamRowViewModel)?.Name;
        if (string.Equals(name, "A", StringComparison.OrdinalIgnoreCase))
        {
            TutorialTargetRegistry.Current.Register(TutorialTargetIds.AnalysisParamAValue, nb);
            nb.Unloaded += (_, _) => TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.AnalysisParamAValue, nb);
        }
        else if (string.Equals(name, "C", StringComparison.OrdinalIgnoreCase))
        {
            TutorialTargetRegistry.Current.Register(TutorialTargetIds.AnalysisParamCValue, nb);
            nb.Unloaded += (_, _) => TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.AnalysisParamCValue, nb);
        }
    }

    private void StepNumberBox_PointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not NumberBox nb) return;

        // Hide the tutorial coach as soon as the user scrolls a coached value box.
        Services.AppServices.Tutorials.NotifyWorkingInteraction(viaArrows: false);

        // Read the modifiers from the EVENT (GetKeyStateForCurrentThread can be stale during a pure wheel
        // event - there is no keyboard message to refresh it, which is why the modifier was not detected).
        var mods = e.KeyModifiers;
        if (StepMultiplier(
                (mods & Windows.System.VirtualKeyModifiers.Shift) != 0,
                (mods & Windows.System.VirtualKeyModifiers.Control) != 0,
                (mods & Windows.System.VirtualKeyModifiers.Menu) != 0) is not double mult)
            return; // no Shift: the panel scrolls (a focused box doesn't step: see StepNumberBox_Loaded)

        int delta = e.GetCurrentPoint(nb).Properties.MouseWheelDelta;
        if (delta == 0) return;
        int dir = Math.Sign(delta);

        // When the box is focused the NumberBox already applied ONE SmallChange step in this direction
        // before this handler runs (its built-in wheel-on-focus behaviour); subtract it so the net change
        // is exactly the modifier step. When unfocused the built-in did not run.
        double builtIn = nb.FocusState != FocusState.Unfocused ? 1.0 : 0.0;
        NudgeNumberBox(nb, dir * (mult - builtIn)); // roll direction = up/down; modifier = step size
        e.Handled = true;
    }

    private void StepNumberBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is not NumberBox nb) return;

        if (e.Key != Windows.System.VirtualKey.Up && e.Key != Windows.System.VirtualKey.Down) return;

        // Arrow nudges: park the tutorial coach off the plot so the graph stays visible.
        Services.AppServices.Tutorials.NotifyWorkingInteraction(viaArrows: true);

        if (StepMultiplier(
                IsKeyDown(Windows.System.VirtualKey.Shift),
                IsKeyDown(Windows.System.VirtualKey.Control),
                IsKeyDown(Windows.System.VirtualKey.Menu)) is not double mult)
            return; // no Shift: let the NumberBox apply its single step

        NudgeNumberBox(nb, (e.Key == Windows.System.VirtualKey.Up ? 1 : -1) * mult);
        e.Handled = true;
    }

    // ---- Parameter coupling ('=' in a value box) --------------------------

    /// <summary>
    /// Opens the coupling picker for <paramref name="target"/>. In an MSA session the OTHER samples'
    /// FIT parameters come first (one submenu per sample; picked as cross-sample "@S..." couplings),
    /// then the active model's own parameters, then "Custom (expression)..." which opens the dialog
    /// for linear / equation-based coupling. Picking an entry makes THIS parameter derived (its value
    /// follows the master in every forward evaluation; never a fit variable — its value box disables
    /// and this picker is then reached via the link icon). An Unlink entry removes the coupling.
    /// </summary>
    /// <param name="onPick">From the Edit Parameter dialog: called with the picked master (key, label, value) instead of
    /// coupling at once; the list then has no Unlink or Custom entries (the dialog has its own).</param>
    private void ShowCouplingFlyout(FrameworkElement anchor, (Parameter Param, Action Refresh) target,
        Action<string, string, double>? onPick = null)
    {
        var model = Services.AppServices.Analysis.Model;
        if (model == null || model.Layers.Count == 0) return;

        var groups = BuildCouplingCandidateGroups(target.Param);
        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom };

        if (onPick == null && !string.IsNullOrEmpty(target.Param.CoupledTo))
        {
            var unlink = new MenuFlyoutItem { Text = $"Unlink (currently = {DescribeCoupling(target.Param)})" };
            unlink.Click += (_, _) =>
            {
                target.Param.CoupledTo = null;
                target.Param.CouplingExpression = null;
                AfterCouplingChanged(target.Refresh);
            };
            flyout.Items.Add(unlink);
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        // Sorted by layer, top to bottom (model settings last): one submenu per layer, the same kind of parameter
        // first in each (coupling a thickness: its Thickness heads every layer's list).
        string? kind = Optimization.Optimize.CollectAllParamsForModel(model).Values
            .FirstOrDefault(fp => ReferenceEquals(fp.Ref, target.Param))?.ParamKey;
        void AddOrganized(IList<MenuFlyoutItemBase> items, List<CouplingCandidate> candidates)
        {
            MenuFlyoutItem Item(CouplingCandidate c)
            {
                var item = new MenuFlyoutItem { Text = c.ParamKey };
                if (c.ParamKey == kind) item.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                item.Click += (_, _) =>
                {
                    if (onPick != null) onPick(c.Key, $"{c.ParamKey}  ·  {c.LayerLabel}", CouplingMasterValue(c.Key) ?? double.NaN);
                    else ApplyCoupling(target, c.Key, expression: null);
                };
                return item;
            }
            foreach (var layer in candidates.GroupBy(c => c.LayerIndex).OrderBy(g => g.First().Number))
            {
                var sub = new MenuFlyoutSubItem { Text = layer.First().LayerLabel };
                foreach (var c in layer.OrderBy(c => c.ParamKey == kind ? 0 : 1)) sub.Items.Add(Item(c));
                items.Add(sub);
            }
        }

        // Other samples (MSA) or beam splitters (System Model) first, one submenu each.
        bool anyCross = false;
        foreach (var g in groups.Where(g => g.Header != null))
        {
            var sub = new MenuFlyoutSubItem { Text = g.Header };
            AddOrganized(sub.Items, g.Items);
            flyout.Items.Add(sub);
            anyCross = true;
        }
        if (anyCross) flyout.Items.Add(new MenuFlyoutSeparator());

        // The active model's own parameters.
        AddOrganized(flyout.Items, groups.First(g => g.Header == null).Items);

        // Custom: any master + a linear / equation-based expression.
        if (onPick == null)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var custom = new MenuFlyoutItem { Text = "Custom (expression)..." };
            custom.Click += async (_, _) => await OpenCouplingExpressionAsync(target);
            flyout.Items.Add(custom);
        }

        flyout.ShowAt(anchor);
    }

    /// <summary>Everything <paramref name="target"/> can be coupled to, for the type-a-name search: by layer, top first;
    /// another sample's (or chip's) parameters carry its name.</summary>
    private List<CouplingChoice> CouplingChoicesFor(Parameter target)
    {
        var choices = new List<CouplingChoice>();
        foreach (var g in BuildCouplingCandidateGroups(target).OrderBy(g => g.Header == null ? 0 : 1))
            foreach (var c in g.Items.OrderBy(c => c.Number))
            {
                string label = $"{c.ParamKey}  ·  {c.LayerLabel}";
                if (g.Header != null) label = $"{label}  ·  {g.Header}";
                choices.Add(new CouplingChoice(c.Key, c.ParamKey, label, CouplingMasterValue(c.Key) ?? double.NaN));
            }
        return choices;
    }

    /// <summary>The current value of a coupling master by its key (own model, or "@S{i}." another sample / chip).</summary>
    private static double? CouplingMasterValue(string key)
        => CouplingMaster(key, Services.AppServices.Analysis.Model).Param?.Value;

    /// <summary>The parameter a coupling key names and the model it is in: <paramref name="model"/>, or with "@S{i}."
    /// another sample's model (a chip's in the System Model). Nulls when there is none.</summary>
    private static (Parameter? Param, ModelObject? Model) CouplingMaster(string key, ModelObject? model)
    {
        var session = Services.AppServices.Analysis;
        string prefix = Optimization.Optimize.CrossSamplePrefix;
        if (key.StartsWith(prefix, StringComparison.Ordinal))
        {
            int dot = key.IndexOf('.', prefix.Length);
            if (dot < 0 || !int.TryParse(key.AsSpan(prefix.Length, dot - prefix.Length), out int i) || i < 0) return (null, null);
            key = key[(dot + 1)..];
            model = session.CurrentSystemModel is { } system && session.SystemActiveChip >= 0
                ? (i < system.BeamSplitters.Count ? system.BeamSplitters[i].Model : null)
                : (i < session.Store.Samples.Count ? session.Store.Samples[i].Model : null);
        }
        return model != null && Optimization.Optimize.CollectAllParamsForModel(model).TryGetValue(key, out var fp) ? (fp.Ref, model) : (null, null);
    }

    /// <summary>True when following <paramref name="master"/>'s couplings (across samples too) comes back to
    /// <paramref name="target"/>: coupling the target to it would close a loop that freezes both, neither fitted.</summary>
    private static bool CouplingLeadsTo(Parameter master, ModelObject? model, Parameter target)
    {
        var seen = new HashSet<Parameter>();
        var m = model;
        for (Parameter? p = master; p != null && seen.Add(p);)
        {
            if (ReferenceEquals(p, target)) return true;
            if (string.IsNullOrEmpty(p.CoupledTo)) return false;
            (p, m) = CouplingMaster(p.CoupledTo, m);
        }
        return false;
    }

    /// <summary>Advanced parameter coupling: any master and a linear or equation-based expression (CouplingDialog).</summary>
    private async Task OpenCouplingExpressionAsync((Parameter Param, Action Refresh) target)
    {
        var groups = BuildCouplingCandidateGroups(target.Param);
        var flat = groups.SelectMany(g => g.Items.OrderBy(it => it.Number).Select(it =>
            (it.Key, Label: g.Header == null ? it.Label : $"{g.Header}:  {it.Label}"))).ToList();
        var dlg = new CouplingDialog(flat, target.Param.CoupledTo, target.Param.CouplingExpression)
        {
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && dlg.ResultKey != null)
            ApplyCoupling(target, dlg.ResultKey, dlg.ResultExpression);
    }

    /// <summary>
    /// Coupling-master candidates for <paramref name="target"/>, grouped: one group per OTHER sample
    /// (Header = sample label; keys are cross-sample "@S{i}.{key}"; only parameters marked FIT - those
    /// are the masters that vary), then the active model's own parameters (Header = null; all layer
    /// parameters, but model-level ones like the angle offset only when actually fit).
    /// </summary>
    /// <summary>A coupling master: its key (cross-model keys carry "@S{i}."), its parameter kind ("Thickness", "A",
    /// "Osc0.Amp"), its layer (combined index, -1 = model setting), that layer's number as shown (the order of the
    /// menus; model settings last), the layer's menu label and the flat label.</summary>
    private sealed record CouplingCandidate(string Key, string ParamKey, int LayerIndex, int Number, string LayerLabel, string Label);

    private static CouplingCandidate Candidate(string key, Optimization.FitParameter fp, ModelObject model)
    {
        bool inStack = fp.LayerIndex >= 0 && fp.LayerIndex < Optimization.Optimize.TotalLayerCount(model);
        string layer = fp.LayerIndex < 0 ? "Model settings"
            : inStack ? LayerFactory.DisplayLabel(model, fp.LayerIndex)
            : $"Layer {fp.LayerIndex}";
        int number = inStack ? LayerFactory.DisplayNumber(model, fp.LayerIndex) : int.MaxValue;
        return new CouplingCandidate(key, fp.LayerIndex < 0 ? fp.Name : fp.ParamKey, fp.LayerIndex, number, layer, FormatCouplingLabel(fp, model));
    }

    private List<(string Header, List<CouplingCandidate> Items)> BuildCouplingCandidateGroups(Parameter target)
    {
        var session = Services.AppServices.Analysis;
        var model = session.Model;
        var groups = new List<(string, List<CouplingCandidate>)>();

        // System Model: a beam-splitter chip couples to the other chips' layer parameters ("@S{chip}.key",
        // resolved across the four chips' models).
        if (session.CurrentSystemModel is { } system && session.SystemActiveChip >= 0)
        {
            for (int ci = 0; ci < system.BeamSplitters.Count; ci++)
            {
                if (ci == session.SystemActiveChip) continue;
                var chipModel = system.BeamSplitters[ci].Model;
                var items = new List<CouplingCandidate>();
                foreach (var kv in Optimization.Optimize.CollectAllParamsForModel(chipModel)
                             .OrderBy(k => k.Value.LayerIndex).ThenBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (kv.Value.LayerIndex < 0 || !string.IsNullOrEmpty(kv.Value.Ref.CoupledTo)) continue;
                    items.Add(Candidate($"{Optimization.Optimize.CrossSamplePrefix}{ci}.{kv.Key}", kv.Value, chipModel));
                }
                if (items.Count > 0)
                    groups.Add((system.BeamSplitters[ci].Name, items));
            }
        }

        if (session.IsMultiSample)
        {
            var samples = session.Store.Samples;
            int active = session.Store.ActiveSampleIndex;
            for (int si = 0; si < samples.Count; si++)
            {
                if (si == active || samples[si].Model == null) continue;
                var items = new List<CouplingCandidate>();
                foreach (var kv in Optimization.Optimize.CollectAllParamsForModel(samples[si].Model)
                             .OrderBy(k => k.Value.LayerIndex).ThenBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!kv.Value.Ref.Fit || !string.IsNullOrEmpty(kv.Value.Ref.CoupledTo)) continue;
                    if (ReferenceEquals(kv.Value.Ref, target)) continue;
                    items.Add(Candidate($"{Optimization.Optimize.CrossSamplePrefix}{si}.{kv.Key}", kv.Value, samples[si].Model));
                }
                if (items.Count > 0)
                    groups.Add(($"Sample: {samples[si].Label}", items));
            }
        }

        var own = new List<CouplingCandidate>();
        foreach (var kv in Optimization.Optimize.CollectAllParamsForModel(model)
                     .OrderBy(k => k.Value.LayerIndex).ThenBy(k => k.Key, StringComparer.Ordinal))
        {
            if (ReferenceEquals(kv.Value.Ref, target)) continue;
            // Model-level params (AngleOffset, backside %, non-uniformity %) are quasi-hidden system
            // parameters: list them only when actually marked for fitting.
            if (kv.Value.LayerIndex < 0 && !kv.Value.Ref.Fit) continue;
            // One that follows the target (perhaps through others) can't be its master: neither would be fitted.
            if (CouplingLeadsTo(kv.Value.Ref, model, target)) continue;
            own.Add(Candidate(kv.Key, kv.Value, model));
        }
        groups.Add((null, own));

        return groups;
    }

    private static string FormatCouplingLabel(Optimization.FitParameter fp, ModelObject model)
    {
        if (fp.LayerIndex < 0) return fp.Name;
        string layer = fp.LayerIndex < Optimization.Optimize.TotalLayerCount(model)
            ? LayerFactory.DisplayLabel(model, fp.LayerIndex)
            : $"Layer {fp.LayerIndex}";
        return $"{fp.ParamKey}  -  {layer}";
    }

    /// <summary>Human-readable coupling text, e.g. "Thickness.Layer1" or "2*x + 10 (x = @S0.Thickness.Layer1)".</summary>
    internal static string DescribeCoupling(Parameter p)
        => string.IsNullOrWhiteSpace(p.CouplingExpression)
            ? p.CoupledTo
            : $"{p.CouplingExpression}  (x = {p.CoupledTo})";

    private void ApplyCoupling((Parameter Param, Action Refresh) target, string key, string expression)
    {
        expression = string.IsNullOrWhiteSpace(expression) || expression.Trim() == "x" ? null : expression.Trim();
        target.Param.CoupledTo = key;
        target.Param.CouplingExpression = expression;
        target.Param.Fit = false;    // derived: never an independent fit variable
        // A cross-sample ("@S…") coupling is this sample's own: the parameter stays multi-sample, so the other samples
        // keep their values and Unlink leaves it per sample. A coupling inside the model is the same in every sample.
        if (!key.StartsWith(Optimization.Optimize.CrossSamplePrefix, StringComparison.Ordinal))
            target.Param.IsMSA = false;
        AfterCouplingChanged(target.Refresh);
    }

    private void AfterCouplingChanged(Action refreshRow)
    {
        var session = Services.AppServices.Analysis;
        session.SyncSharedParametersToAllSamples();          // designation + cross-sample value resolution
        Optimization.Optimize.ApplyCouplings(session.Model); // immediate within-model snap (single-sample too)
        refreshRow();                                        // refresh + regenerate (Edited)
    }

    /// <param name="anchor">Where the coupling list opens when "=" is typed in the dialog's value box (null: the
    /// expression dialog instead).</param>
    /// <param name="systemValue">A System Model value: multi-sample (MSA) and coupling don't apply to it.</param>
    private async Task EditParameterAsync(Parameter param, Action applyEdited, string unitLabel = "", FrameworkElement? anchor = null,
        bool systemValue = false)
    {
        if (param == null) return;

        var dialog = new EditParameterDialog(param, showMsa: !systemValue && CanToggleMsa(param.IsMSA), unitLabel, canCouple: !systemValue)
        {
            XamlRoot = XamlRoot,
            // "=" in its value box: type a name (or Browse the list by layer); the pick shows in it, and Apply couples.
            PickCoupling = systemValue ? null : (box, picked) => ShowCouplingFlyout(box, (param, applyEdited), picked),
            CouplingChoices = systemValue ? null : CouplingChoicesFor(param),
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && dialog.PickedCouplingKey is { } master)
        {
            ApplyCoupling((param, applyEdited), master, expression: null);
            return;
        }
        // "=" in its value box: the coupling list at the parameter (as "=" in a value box always did); its Advanced
        // Parameter Coupling: the expression dialog.
        if (dialog.Coupling == ParameterCoupling.Pick && anchor is not null)
        {
            ShowCouplingFlyout(anchor, (param, applyEdited));
            return;
        }
        if (dialog.Coupling != ParameterCoupling.None)
        {
            await OpenCouplingExpressionAsync((param, applyEdited));
            return;
        }
        if (result != ContentDialogResult.Primary) return;

        // Propagate edited designations/bounds to sibling samples per the MSA rules, then refresh.
        Services.AppServices.Analysis.SyncSharedParametersToAllSamples();
        applyEdited();
        RefreshMsaTable();
    }

    private enum AddMode { Above, Below, Replace }

    /// <summary>Full-width, menu-like kind shortcut in the add flyout ("Cauchy", "Oscillator",
    /// "from File"). These also carry the tutorial targets the Above menu items used to.</summary>
    private Button MakeAddKindButton(string kind)
    {
        var b = new Button
        {
            Content = kind,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 6, 10, 6),
        };
        b.Click += async (_, _) =>
        {
            AddAboveFlyout.Hide();
            await AddOrReplaceAsync(kind, AddMode.Above);
        };

        if (kind == "Cauchy") _addCauchyItem = b;
        else if (kind == LayerFactory.FromFileKind) _addFromFileItem = b;
        return b;
    }

    private List<Analysis.MaterialLibraryItem>? _addSearchPool;

    private void RefreshAddSearchPool()
    {
        try
        {
            _addSearchPool = Analysis.MaterialLibrary.GetSearchPool();
        }
        catch
        {
            _addSearchPool = new List<Analysis.MaterialLibraryItem>();
        }
    }

    private void AddFlyout_Opened(object? sender, object e)
    {
        // Fresh library scan (cheap) + immediate focus so a known name can be typed right away.
        RefreshAddSearchPool();
        AddSearchBox.Text = string.Empty;
        AddSearchBox.ItemsSource = null;
        AddSearchBox.Focus(FocusState.Programmatic);
    }

    /// <summary>Exact name first ("Si" beats "Si3N4"), then starts-with, then contains; plus the
    /// virtual EMA entry. Shared by every material search box.</summary>
    private List<Analysis.MaterialLibraryItem> RankMaterialSearch(string q)
    {
        return Analysis.MaterialLibrary.Search(q, _addSearchPool ?? new List<Analysis.MaterialLibraryItem>());
    }

    /// <summary>Enter resolution: chosen suggestion wins; else an EXACT pool match; else the top
    /// suggestion (shared by every material search box).</summary>
    private Analysis.MaterialLibraryItem? ResolveSearchChoice(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var item = args.ChosenSuggestion as Analysis.MaterialLibraryItem;
        if (item is null)
        {
            string q = (args.QueryText ?? sender.Text ?? string.Empty).Trim();
            item = _addSearchPool?.FirstOrDefault(i => string.Equals(i.Name, q, StringComparison.OrdinalIgnoreCase));
            if (item is null && string.Equals(q, "EMA", StringComparison.OrdinalIgnoreCase))
                item = new Analysis.MaterialLibraryItem("EMA (effective medium mix)", Analysis.MaterialLibrary.EmaSentinel, "Functions");
            item ??= (sender.ItemsSource as IEnumerable<Analysis.MaterialLibraryItem>)?.FirstOrDefault();
        }

        return item;
    }

    /// <summary>Loads a search result into a material (EMA sentinel or file; fits disabled, recents
    /// updated); shows the error dialog itself and returns null on failure.</summary>
    private async Task<(IMaterialModel Material, string Label)?> LoadSearchedMaterialAsync(Analysis.MaterialLibraryItem item)
    {
        try
        {
            if (item.FilePath == Analysis.MaterialLibrary.EmaSentinel)
                return (LayerFactory.CreateEmaFilm(), "EMA");

            var (material, label) = MaterialFileLoader.Load(item.FilePath);
            LayerFactory.DisableFits(material);
            ClearCoupledTarget(material);
            Analysis.MaterialLibrary.AddRecent(item.FilePath);
            return (material, label);
        }
        catch (Exception ex)
        {
            Services.AppLog.Error($"Material search load failed for '{item.FilePath}'", ex);
            await new ContentDialog
            {
                Title = "Material failed to load",
                Content = ex.Message,
                CloseButtonText = "OK",
                XamlRoot = XamlRoot,
            }.ShowAsync();
            return null;
        }
    }

    private static Button MakePickerItemButton(string text) => new()
    {
        Content = text,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Left,
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
        BorderThickness = new Thickness(0),
        Padding = new Thickness(10, 6, 10, 6),
    };

    /// <summary>
    /// The one material-picking experience, reused everywhere a material can be chosen (add
    /// below, replace, EMA slots, uniaxial arms): auto-focused search box + the kind shortcuts,
    /// with optional extra entries appended (e.g. Void / Coupled for EMA slots).
    /// </summary>
    private Flyout CreateMaterialPickerFlyout(Func<(IMaterialModel Material, string Label), Task> onPicked,
        params FrameworkElement[] extras)
    {
        var panel = new StackPanel { Width = 270, Spacing = 6 };
        var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom, Content = panel };

        var box = new AutoSuggestBox
        {
            PlaceholderText = "Search materials (Si, Al, EMA...)",
            QueryIcon = new SymbolIcon(Symbol.Find),
            TextMemberPath = "Name",
        };
        box.TextChanged += (sb, args) =>
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            sb.ItemsSource = RankMaterialSearch(sb.Text?.Trim() ?? string.Empty);
        };
        box.QuerySubmitted += async (sb, args) =>
        {
            var item = ResolveSearchChoice(sb, args);
            if (item is null) return;
            flyout.Hide();
            if (await LoadSearchedMaterialAsync(item) is { } m)
                await onPicked(m);
        };
        panel.Children.Add(box);

        foreach (var kind in LayerFactory.MaterialKinds)
        {
            string k = kind;
            var b = MakePickerItemButton(kind);
            b.Click += async (_, _) =>
            {
                flyout.Hide();
                if (await LoadMaterialAsync(k) is { } m)
                    await onPicked(m);
            };
            panel.Children.Add(b);
        }

        foreach (var ex in extras)
            panel.Children.Add(ex);

        flyout.Opened += (_, _) =>
        {
            RefreshAddSearchPool();
            box.Text = string.Empty;
            box.ItemsSource = null;
            box.Focus(FocusState.Programmatic);
        };

        return flyout;
    }

    /// <summary>Layer picker for coupled placements: every layer of the model (front, then backside films: the combined
    /// index) except <paramref name="exclude"/> (the layer being coupled; -1 for a layer not in the stack yet). Returns
    /// the chosen layer's combined index or -1.</summary>
    private async Task<int> PickLayerAsync(int exclude, string title = "Coupled to which layer?")
    {
        var model = Services.AppServices.Analysis.Model;
        int count = model == null ? 0 : Optimization.Optimize.TotalLayerCount(model);
        var choices = Enumerable.Range(0, count).Where(i => i != exclude)
            .OrderBy(i => LayerFactory.DisplayNumber(model!, i)).ToList();   // -2, -1, 0 (substrate), 1, 2, ...
        if (model == null || choices.Count == 0)
        {
            await ShowErrorAsync("Coupled layer", "There is no layer available to couple to here.");
            return -1;
        }

        var combo = new ComboBox { MinWidth = 240 };
        foreach (int i in choices)
            combo.Items.Add(LayerFactory.DisplayLabel(model, i));
        // The usual target is the neighbor toward the substrate (Layer 2 -> 1, Layer -2 -> -1, Layer -1 -> 0).
        int near = -1;
        if (exclude >= 0 && exclude < count)
        {
            int n = LayerFactory.DisplayNumber(model, exclude);
            int want = n > 0 ? n - 1 : n < 0 ? n + 1 : int.MinValue;
            near = choices.FindIndex(i => LayerFactory.DisplayNumber(model, i) == want);
        }
        combo.SelectedIndex = near >= 0 ? near : choices.Count - 1;

        var dlg = new ContentDialog
        {
            Title = title,
            Content = combo,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary && combo.SelectedIndex >= 0 ? choices[combo.SelectedIndex] : -1;
    }

    /// <summary>A coupled layer read from a file: its target was a layer of the model it was saved from (perhaps another
    /// sample), so it is cleared and <see cref="MaybeResolveCoupledAsync"/> asks for the target here.</summary>
    private static void ClearCoupledTarget(IMaterialModel material)
    {
        if (material is not CoupledModel cm) return;
        cm.TargetLayerIndex = -1;
        cm.TargetSampleIndex = -1;
    }

    /// <summary>A picked Coupled function (library "Coupled" file) has no target yet: ask the ONE
    /// question (which layer) and wire it. Non-coupled materials pass through untouched.
    /// <paramref name="replacing"/>: the material replaces the selected layer's, which can't be its own target.</summary>
    private async Task<(IMaterialModel Material, string Label)?> MaybeResolveCoupledAsync((IMaterialModel Material, string Label) m,
        bool replacing = false)
    {
        if (m.Material is not CoupledModel cm || cm.TargetLayerIndex >= 0) return m;
        var model = Services.AppServices.Analysis.Model;
        var layers = model == null ? new List<LayerModel>() : model.Layers.Concat(model.BacksideLayers).ToList();
        int self = replacing && _vm.SelectedRow?.Layer is { } sel ? layers.IndexOf(sel) : -1;
        int t = await PickLayerAsync(self);
        if (t < 0) return null;
        cm.TargetLayerIndex = t;
        return (cm, $"= {layers[t].Name}");
    }

    private void AddSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        sender.ItemsSource = RankMaterialSearch(sender.Text?.Trim() ?? string.Empty);
    }

    private async void AddSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var item = ResolveSearchChoice(sender, args);
        if (item is null) return;
        AddAboveFlyout.Hide();
        await AddSearchedMaterialAsync(item);
    }

    private async Task AddSearchedMaterialAsync(Analysis.MaterialLibraryItem item)
    {
        if (await LoadSearchedMaterialAsync(item) is not { } m) return;
        if (await MaybeResolveCoupledAsync(m) is not { } r) return;
        _vm.AddLayer(r.Material, r.Label, above: true);
    }

    private async Task AddOrReplaceAsync(string kind, AddMode mode)
    {
        var loaded = await LoadMaterialAsync(kind);
        if (loaded is not { } m0) return;
        if (await MaybeResolveCoupledAsync(m0, replacing: mode == AddMode.Replace) is not { } m) return;

        switch (mode)
        {
            case AddMode.Replace: _vm.ReplaceSelectedMaterial(m.Material, m.Label); break;
            case AddMode.Below: _vm.AddLayer(m.Material, m.Label, above: false); break;
            default: _vm.AddLayer(m.Material, m.Label, above: true); break;
        }
    }

    /// <summary>Creates a material of the given kind (or loads one from a picked file). Returns null if cancelled.</summary>
    private async Task<(IMaterialModel Material, string Label)?> LoadMaterialAsync(string kind)
    {
        if (kind == LayerFactory.FromFileKind)
        {
            // Prefer the bundled material library (the shipped "layers" folder); it also offers a
            // Browse option for arbitrary files. Fall back to a plain file picker if the library
            // folder isn't present for some reason.
            string? filePath;
            if (Analysis.MaterialLibrary.FolderExists)
            {
                var dialog = new Dialogs.MaterialLibraryDialog { XamlRoot = XamlRoot };
                var result = await dialog.ShowAsync();
                if (result != ContentDialogResult.Primary && dialog.ResultFilePath == null) return null;
                filePath = dialog.ResultFilePath;
            }
            else
            {
                filePath = await PickFileAsync(".nk", ".txt", ".json");
            }

            if (filePath == null) return null;
            if (filePath == Analysis.MaterialLibrary.EmaSentinel)
                return (LayerFactory.CreateEmaFilm(), "EMA");
            IMaterialModel material;
            string label;
            try
            {
                (material, label) = MaterialFileLoader.Load(filePath);
            }
            catch (Exception ex)
            {
                // As for a search result: say why, and nothing is picked (the AI's prompts then keep its estimate).
                Services.AppLog.Error($"Material load failed for '{filePath}'", ex);
                await ShowErrorAsync("Material failed to load", ex.Message);
                return null;
            }

            // Opened layer files arrive as fixed references: their parameterization fits start OFF.
            LayerFactory.DisableFits(material);
            ClearCoupledTarget(material);

            // USER files only — never for the bundled library (it ships in the install folder;
            // renaming there would break the library, and the install folder must never become
            // the remembered working folder).
            if (!filePath.StartsWith(Analysis.MaterialLibrary.FolderPath, StringComparison.OrdinalIgnoreCase))
            {
                Services.LastFolder.Note(filePath);
                // An FS-1 layer file keeps its name: FS-1 models name their layer files, and the instrument reads them.
                if (!FsModelImporter.IsLayerFile(filePath))
                    await MaybeOfferFormatUpgradeAsync(filePath, ".nk", "layer");
            }

            return (material, label);
        }

        return (LayerFactory.CreateMaterial(kind), kind);
    }

    private void FitFlyout_Opening(object sender, object e)
    {
        // Show the map fit only with mapping data loaded, and the dynamic fits only with a dynamic series.
        bool hasMap = Services.AppServices.Analysis.CurrentMap != null;
        bool hasDyn = Services.AppServices.Analysis.HasDynamicData;
        MapFitItem.Visibility = hasMap ? Visibility.Visible : Visibility.Collapsed;
        DynamicFitItem.Visibility = hasDyn ? Visibility.Visible : Visibility.Collapsed;
        DynamicFitBackItem.Visibility = hasDyn ? Visibility.Visible : Visibility.Collapsed;
        DynamicFitSeparator.Visibility = (hasMap && hasDyn) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void FitMapData_Click(object sender, RoutedEventArgs e)
        => await _vm.FitMapDataAsync();

    private async void FitDynamic_Click(object sender, RoutedEventArgs e)
        => await _vm.FitDynamicDataAsync(backwards: false);

    private async void FitDynamicBackwards_Click(object sender, RoutedEventArgs e)
        => await _vm.FitDynamicDataAsync(backwards: true);

    private async void SimulateData_Click(object sender, RoutedEventArgs e)
    {
        if (Services.AppServices.Analysis.IsSystemMode)
        {
            await ShowErrorAsync("Simulate data", "Simulation needs a sample model; it is not available for System Model data.");
            return;
        }
        var dialog = new Dialogs.SimulateDataDialog { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        await EndRunningOperationAsync();   // the simulation is made from the model as the fit leaves it
        try
        {
            var wls = dialog.BuildWavelengths();
            var angles = dialog.BuildAngles();
            if (wls == null || angles == null)
            {
                await ShowErrorAsync("Simulate data", "Invalid wavelength or angle range.");
                return;
            }

            var session = Services.AppServices.Analysis;
            if (dialog.IsDynamicSimulation)
                session.SimulateDynamicData(wls, angles, dialog.SelectedDataType, dialog.BuildLineshapes());
            else
                session.SimulateData(wls, angles, dialog.SelectedDataType, dialog.BuildLineshapes(),
                    dialog.IsPolarized, dialog.AmplitudeChannels);

            // Transmission ellipsometry (the model's backside-reflection option) leaves out the wavelengths where no
            // light gets through.
            var simulated = session.CurrentDynamic ?? session.MeasuredData;
            if (dialog.SelectedDataType == SampleDataType.Ellipsometry && session.Model?.IsTransmissionEllipsometry == true
                && simulated != null && simulated.Wavelengths.Length < wls.Length)
            {
                await ShowErrorAsync("Simulate data",
                    $"{wls.Length - simulated.Wavelengths.Length} of the {wls.Length} wavelengths were left out: the sample " +
                    $"transmits less than {AnalysisSession.MinSimulatedTransmittance:0e0} there, so the transmitted " +
                    $"Psi and Delta are undefined. Simulated: {simulated.Wavelengths.Min():0.#}–{simulated.Wavelengths.Max():0.#} nm.");
            }
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Simulate data failed", ex.Message);
        }
    }

    /// <summary>
    /// The bulk training-set generator: right-click Generate → Latin-hypercube sample every
    /// Fit-enabled parameter within its Min/Max bounds, run the app's own forward model for each
    /// sample, write one Parquet file. The dialog stays open showing progress; the live model is
    /// never touched (the engine works on clones). Or from a recipe (Assets\ML\fs8_training_recipes.json): one
    /// AI class (or all of them) on a substrate, physical ranges, nuisances and depolarization included.
    /// </summary>
    /// <summary>The substrate choice that generates every substrate (si, glass, sio2) in one run.</summary>
    private const string AllSubstrates = "all (si, glass, sio2)";

    /// <summary>"42s", "3:07" or "1:02:15".</summary>
    private static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : t.TotalMinutes >= 1 ? $"{t.Minutes}:{t.Seconds:00}" : $"{t.Seconds}s";
    }

    private async void GenerateTrainingSet_Click(object sender, RoutedEventArgs e)
    {
        var session = Services.AppServices.Analysis;
        var model = session.Model;
        var varying = model is { Layers.Count: > 0 } ? Analysis.TrainingSetGenerator.VaryingParameters(model) : new();

        Analysis.TrainingRecipe recipe = null;
        try { recipe = Analysis.TrainingRecipe.Load(); }
        catch (Exception ex) { Services.AppLog.Warn($"Training recipes not loaded: {ex.Message}"); }

        // Source: the current model's Fit parameters (classic), one recipe class, or every recipe class.
        var sourceCombo = new ComboBox { Header = "Source", HorizontalAlignment = HorizontalAlignment.Stretch };
        sourceCombo.Items.Add("Current model (its Fit parameters and bounds)");
        var recipeClasses = recipe?.Classes.Keys.ToList() ?? new List<string>();
        foreach (var c in recipeClasses) sourceCombo.Items.Add($"Recipe: {c}");
        if (recipeClasses.Count > 0) sourceCombo.Items.Add("Recipe: all classes (one file each)");
        // two-layer stacks, after the classes (each on the substrates its recipe lists)
        var recipeStacks = recipe?.Stacks?.Keys.ToList() ?? new List<string>();
        // index of the first "Stack" item: after the classes and their "all classes" item (none without classes)
        int stackBase = 1 + recipeClasses.Count + (recipeClasses.Count > 0 ? 1 : 0);
        string StackSubs(string s) => string.Join(", ", recipe.Stacks[s].Substrates ?? new List<string> { "si" });
        foreach (var s in recipeStacks) sourceCombo.Items.Add($"Stack: {s} ({StackSubs(s)})");
        if (recipeStacks.Count > 0) sourceCombo.Items.Add("Stack: all stacks (one file each)");
        // named batches (recipe "batches"): a fixed list of (source, substrate) files, last
        var recipeBatches = recipe?.Batches?.Keys.ToList() ?? new List<string>();
        int batchBase = stackBase + recipeStacks.Count + (recipeStacks.Count > 0 ? 1 : 0);
        foreach (var b in recipeBatches) sourceCombo.Items.Add($"Batch: {b} ({recipe.Batches[b].Jobs.Count} files)");
        sourceCombo.SelectedIndex = varying.Count > 0 || recipeClasses.Count == 0 ? 0 : 1;
        var substrateCombo = new ComboBox { Header = "Substrate", SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var s in new[] { "si", "glass", "sio2", AllSubstrates }) substrateCombo.Items.Add(s);

        var countBox = new NumberBox { Header = "Samples", Value = 100_000, Minimum = 10, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var seedBox = new NumberBox { Header = "Random seed", Value = 0, Minimum = 0 };
        var gridCombo = new ComboBox { Header = "Spectral grid", SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        gridCombo.Items.Add("FS-8 LEDs");
        gridCombo.Items.Add("FS-4 LEDs");
        gridCombo.Items.Add("Current measured data grid");
        var aoiBox = new NumberBox { Header = "Angle of incidence (°)", Value = 65, Minimum = 0, Maximum = 90 };
        bool hasData = session.MeasuredData != null && session.MeasuredData.Wavelengths.Length > 0;

        var paramList = string.Join(", ", varying.Select(p => p.Name));
        var infoText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        void UpdateSource()
        {
            int si = sourceCombo.SelectedIndex;
            bool fromRecipe = si > 0;
            bool isBatch = si >= batchBase && recipeBatches.Count > 0;
            substrateCombo.Visibility = fromRecipe && !isBatch ? Visibility.Visible : Visibility.Collapsed;
            if (isBatch)
            {
                var b = recipe.Batches[recipeBatches[si - batchBase]];
                countBox.Value = b.Count;
                infoText.Text = $"{b.Description}\n{b.Jobs.Count} files, {b.Count:N0} rows each:\n" +
                    string.Join("\n", b.Jobs.GroupBy(j => j.Substrate).Select(g => $"  {g.Key}: {string.Join(", ", g.Select(j => j.Source))}")) +
                    "\nYou pick a folder; the files go in a new dated folder inside it (fs8_training_<date>_<time>).";
                return;
            }
            infoText.Text = !fromRecipe
                ? (varying.Count > 0 ? $"Varying {varying.Count} parameter(s) within their bounds:\n{paramList}"
                    : "The current model has no Fit parameters with bounds: enable Fit and set Min/Max, or pick a recipe.")
                : si <= recipeClasses.Count
                    ? $"{recipe.Classes[recipeClasses[si - 1]].Description}\nPhysical ranges from the recipe; nuisances (native oxide, backside, roughness, grading, non-uniformity) and depolarization included."
                    : si < stackBase
                        ? $"Every recipe class ({string.Join(", ", recipeClasses)}), one file each."
                        : si < stackBase + recipeStacks.Count
                            ? $"{recipe.Stacks[recipeStacks[si - stackBase]].Description}\nTwo layers on {StackSubs(recipeStacks[si - stackBase])}, each sampled like its recipe class; complexities: top roughness, grading, non-uniformity, backside (glass/sio2). Labels: Thickness_top/bot, top_*, bot_*; flags opaque_top/bot."
                            : $"Every two-layer stack ({string.Join(", ", recipeStacks)}), one file each; a stack not defined on the chosen substrate is skipped.";
            if (fromRecipe)
                infoText.Text += "\nYou pick a folder; the files go in a new dated folder inside it (fs8_training_<date>_<time>).";
        }
        sourceCombo.SelectionChanged += (_, _) => UpdateSource();
        UpdateSource();
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0, Visibility = Visibility.Collapsed };
        var statusText = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        panel.Children.Add(sourceCombo);
        panel.Children.Add(substrateCombo);
        panel.Children.Add(infoText);
        panel.Children.Add(countBox);
        panel.Children.Add(seedBox);
        panel.Children.Add(gridCombo);
        panel.Children.Add(aoiBox);
        // progress + status pinned below the scrolling settings, so a long source description never hides them
        var footer = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(progressBar);
        footer.Children.Add(statusText);
        var content = new StackPanel { MinWidth = 380 };
        content.Children.Add(new ScrollViewer { Content = panel, MaxHeight = 460 });
        content.Children.Add(footer);

        var dialog = new ContentDialog
        {
            Title = "Generate training set",
            Content = content,
            PrimaryButtonText = "Generate...",
            SecondaryButtonText = "Cancel generation",
            IsSecondaryButtonEnabled = false,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        gridCombo.SelectionChanged += (_, _) =>
        {
            bool current = gridCombo.SelectedIndex == 2;
            aoiBox.Visibility = current ? Visibility.Collapsed : Visibility.Visible;
        };

        System.Threading.CancellationTokenSource cts = null;
        bool running = false;

        dialog.PrimaryButtonClick += async (d, args) =>
        {
            args.Cancel = true;                       // keep-open pattern
            if (running) return;

            double[] wls;
            List<double> angles;
            List<LedLineshape> leds;
            if (gridCombo.SelectedIndex == 2)
            {
                if (!hasData)
                {
                    statusText.Text = "No measured data loaded — pick an LED preset instead.";
                    statusText.Visibility = Visibility.Visible;
                    return;
                }
                var md = session.MeasuredData;
                wls = md.Wavelengths;
                angles = new List<double>(md.SelectedAngles.Count > 0 ? md.SelectedAngles : md.AnglesOfIncidence);
                leds = md.LedLineshapes;
            }
            else
            {
                leds = Data.FsLedDefaults.LedsFor(isFs8: gridCombo.SelectedIndex == 0);
                wls = leds.Select(ls => ls.P).ToArray();
                angles = new List<double> { aoiBox.Value };
            }

            int source = sourceCombo.SelectedIndex;
            string substrate = (string)substrateCombo.SelectedItem ?? "si";
            if (source == 0 && varying.Count == 0)
            {
                statusText.Text = "No parameters to vary: enable Fit on the parameters to sample and give each a Min/Max, or pick a recipe.";
                statusText.Visibility = Visibility.Visible;
                return;
            }
            var classes = source == 0 ? null
                : source <= recipeClasses.Count ? new List<string> { recipeClasses[source - 1] }
                : source < stackBase ? recipeClasses
                : source < stackBase + recipeStacks.Count ? new List<string> { recipeStacks[source - stackBase] }
                : source < batchBase ? recipeStacks
                : recipe.Batches[recipeBatches[source - batchBase]].Jobs.Select(j => j.Source).Distinct().ToList();
            var batchJobs = source >= batchBase && recipeBatches.Count > 0
                ? recipe.Batches[recipeBatches[source - batchBase]].Jobs.Select(j => (Sub: j.Substrate, Cls: j.Source)).ToList()
                : null;

            IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero
                : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            string start = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string path;
            if (classes == null)
            {
                path = Tutorial.NativeOpenFileDialog.PickSaveFile(
                    hwnd, start, "Save training set", "training_set", ("Parquet dataset", ".parquet"));
                if (path is null) return;
            }
            else
            {
                // Recipe runs: pick a folder; the files go in a new date-stamped folder inside it
                // (fs8_training_2026-10-30_1432\training_<class>_<substrate>.parquet).
#if HAS_UNO
                string? folderPath = Tutorial.MacFileDialogs.PickFiles(start, "Choose a folder for the training set", Array.Empty<string>(), folders: true).FirstOrDefault();
#else
                var picker = new Windows.Storage.Pickers.FolderPicker();
                picker.FileTypeFilter.Add("*");
                if (hwnd != IntPtr.Zero) WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                string? folderPath = (await picker.PickSingleFolderAsync())?.Path;
#endif
                if (folderPath is null) return;
                string runDir = System.IO.Path.Combine(folderPath, $"fs8_training_{DateTime.Now:yyyy-MM-dd_HHmm}");
                System.IO.Directory.CreateDirectory(runDir);
                path = System.IO.Path.Combine(runDir, "training.parquet");   // only its folder is used
            }

            running = true;
            cts = new System.Threading.CancellationTokenSource();
            d.IsPrimaryButtonEnabled = false;
            d.IsSecondaryButtonEnabled = true;
            progressBar.Visibility = Visibility.Visible;
            statusText.Visibility = Visibility.Visible;
            int count = (int)countBox.Value;
            statusText.Text = $"Generating {count:N0} samples...";
            var sw = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                var progress = new Progress<double>(f =>
                {
                    progressBar.Value = f;
                    statusText.Text = $"Generating... {f * 100:0}%  ({sw.Elapsed.TotalSeconds:0}s)";
                });
                if (classes == null)
                {
                    int finite = await Analysis.TrainingSetGenerator.GenerateParquetAsync(
                        model, wls, angles, leds, count, (int)seedBox.Value, path, progress, cts.Token);
                    sw.Stop();
                    statusText.Text = $"Done: {count:N0} samples ({finite:N0} fully finite) in {sw.Elapsed.TotalSeconds:0.0}s\n{path}";
                }
                else
                {
                    // Every (substrate, class) pair: one file each, training_<class>_<substrate>.parquet in the run's dated
                    // folder. One bar for the whole run: file i of n, and how far through it.
                    var substrates = substrate == AllSubstrates ? new List<string> { "si", "glass", "sio2" } : new List<string> { substrate };
                    // a class or stack restricted to some substrates (recipe "substrates": multiOsc, metalOnSiO2 on Si
                    // only) is skipped elsewhere
                    var jobs = batchJobs ?? substrates.SelectMany(s => classes
                            .Where(c => recipe.Classes != null && recipe.Classes.TryGetValue(c, out var rc) ? rc.OnSubstrate(s)
                                : recipe.Stacks == null || !recipe.Stacks.TryGetValue(c, out var rs) || rs.OnSubstrate(s))
                            .Select(c => (Sub: s, Cls: c))).ToList();
                    var written = new List<string>();
                    for (int ji = 0; ji < jobs.Count; ji++)
                    {
                        var (sub, cls) = jobs[ji];
                        int index = ji;
                        string prefix = recipe.Stacks != null && recipe.Stacks.ContainsKey(cls) ? "training_stack_" : "training_";
                        string file = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, $"{prefix}{cls}_{sub}.parquet");
                        var jobProgress = new Progress<double>(f =>
                        {
                            double overall = (index + f) / jobs.Count;
                            progressBar.Value = overall;
                            string eta = overall > 0.02
                                ? $", about {FormatDuration(sw.Elapsed.TotalSeconds * (1 - overall) / overall)} left" : "";
                            statusText.Text = $"{cls} on {sub} (file {index + 1} of {jobs.Count}): {f * 100:0}%\n" +
                                              $"Overall {overall * 100:0}%  ·  {FormatDuration(sw.Elapsed.TotalSeconds)} elapsed{eta}";
                        });
                        int rows = await Analysis.TrainingSetGenerator.GenerateRecipeParquetAsync(
                            recipe, cls, sub, wls, angles, leds, count, (int)seedBox.Value, file, jobProgress, cts.Token);
                        written.Add($"{cls} on {sub}: {rows:N0} rows → {System.IO.Path.GetFileName(file)}");
                    }
                    written.Add($"Folder: {System.IO.Path.GetDirectoryName(path)}");
                    sw.Stop();
                    statusText.Text = $"Done in {sw.Elapsed.TotalSeconds:0.0}s\n" + string.Join("\n", written);
                }
                progressBar.Value = 1;
            }
            catch (OperationCanceledException)
            {
                statusText.Text = "Cancelled. Files that finished before the cancel are kept; the one in progress was not written.";
            }
            catch (Exception ex)
            {
                statusText.Text = $"Failed: {ex.Message}";
            }
            finally
            {
                running = false;
                d.IsPrimaryButtonEnabled = true;
                d.IsSecondaryButtonEnabled = false;
            }
        };

        // Cancel generation: stops the run, the dialog stays open to show what was kept. Close also cancels.
        dialog.SecondaryButtonClick += (d, args) =>
        {
            args.Cancel = true;
            if (!running) return;
            cts?.Cancel();
            d.IsSecondaryButtonEnabled = false;
            statusText.Text = "Cancelling...";
        };
        dialog.CloseButtonClick += (_, _) => cts?.Cancel();
        await dialog.ShowAsync();
    }

    /// <summary>The layer structure the user chose for this AI fit (right-click ▸ AI fit with layer structure), or null:
    /// the AI's path of that class is taken instead of its own pick (it fits every class anyway).</summary>
    private string _forcedStructure;

    /// <summary>The under-layer the user defined at the prompt in this AI fit (null: the AI's estimate kept). A known,
    /// fixed layer: every sample's model uses it, and the multi-sample fit never frees its optics.</summary>
    private (IMaterialModel Material, string Label)? _userUnderlayer;

    /// <summary>Right-click ▸ AI fit with layer structure: the AI fit, taking the chosen structure (the AI can mistake the
    /// order of two similar films — Cauchy on Tauc-Lorentz vs the reverse — when 8 LEDs can't tell them apart).</summary>
    private async void AiStructure_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string cls }) return;
        _forcedStructure = cls;
        try { await RunAiFitV2Async(null); }
        finally { _forcedStructure = null; }
    }

    /// <summary>The user's forced structure: its path moved to the front of the result (null when not found).</summary>
    private Services.Fs8V2Path ApplyForcedStructure(Services.Fs8V2Result result)
    {
        if (_forcedStructure == null) return result.Paths[0];
        var forced = result.Paths.FirstOrDefault(p => p.Class == _forcedStructure);
        if (forced == null) return null;
        result.Paths.Remove(forced);
        result.Paths.Insert(0, forced);
        result.Best = forced.Base;
        (result.Final, result.MseBase, result.MseFinal, result.Trail, result.Ladder) = (forced.Final, forced.MseBase, forced.MseFinal, forced.Trail, forced.Ladder);
        forced.Trail.Add($"Layer structure chosen by you: {Services.Fs8V2InferenceService.ClassName(forced.Class)}.");
        return forced;
    }

    /// <summary><see cref="ApplyForcedStructure"/> on <paramref name="result"/>; false, after telling the user, when the AI
    /// has no model of the chosen structure there.</summary>
    private async Task<bool> TakeForcedStructureAsync(Services.Fs8V2Result result)
    {
        if (ApplyForcedStructure(result) != null) return true;
        await ShowErrorAsync("AI fit", $"The AI has no {Services.Fs8V2InferenceService.ClassName(_forcedStructure)} model for this substrate.");
        return false;
    }

    /// <summary>True while <paramref name="data"/> is loaded (the active data, or one of the samples): an AI result
    /// belongs to the data it ran on.</summary>
    private static bool AiDataLoaded(EllipsometryData data)
    {
        var session = Services.AppServices.Analysis;
        return ReferenceEquals(session.MeasuredData, data) || session.Store.Samples.Any(s => ReferenceEquals(s.Data, data));
    }

    private async void AiSubstrate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key }) return;
        if (Services.Fs8V2InferenceService.IsAvailable(key == "metal" ? "si" : key))
        {
            await RunAiFitV2Async(key);
            return;
        }
        await ShowErrorAsync("AI fit", "No AI model is installed for this substrate.");
    }

    /// <summary>
    /// AI fit v2: the physics-trained experts (Services.Fs8V2InferenceService) -- every exported class, thickness scan
    /// + LM per candidate, then each class's ladder of complexities. The report shows what the AI inferred and what the
    /// ladder made of it; the user applies the pick or the runner-up (a history snapshot first) or keeps the model.
    /// </summary>
    private async System.Threading.Tasks.Task RunAiFitV2Async(string substrate)
    {
        var session = Services.AppServices.Analysis;
        if (session.MeasuredData == null)
        {
            await ShowErrorAsync("AI fit", "Load or simulate FS-8 data first.");
            return;
        }
        // null = detect: every substrate with a v2 model runs, the lowest final RMSE wins (Si vs glass spectra
        // differ far more than any film can mimic); "metal" = the user's own substrate (the Si export's film-on-metal experts)
        bool forceMetal = substrate == "metal";
        if (forceMetal) substrate = "si";
        var subs = substrate != null ? new[] { substrate }
            : Services.Fs8V2InferenceService.Substrates.Where(Services.Fs8V2InferenceService.IsAvailable).ToArray();
        if (subs.Length == 0 || !Services.Fs8V2InferenceService.IsAvailable(subs[0]))
        {
            await ShowErrorAsync("AI fit", $"No v2 model for {substrate ?? "any substrate"} yet (Assets\\ML\\fs8v2_experts_<substrate>.onnx).");
            return;
        }

        AiFitButton.IsEnabled = false;
        var data = session.MeasuredData;
        // The data can change while the AI runs or asks (another file opened, a live measurement): the result belongs to
        // the data it ran on, so it is dropped then.
        bool DataChanged()
        {
            if (AiDataLoaded(data)) return false;
            _vm.FitStatus = "AI fit discarded: the data changed.";
            return true;
        }
        try
        {
            _vm.FitStatus = "AI fit: running the experts...";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // the substrates run concurrently: each Run's phases end on a few long fits, so one alone leaves cores idle
            // (~20 % faster; identical results to running them one after another)
            var perSub = (await System.Threading.Tasks.Task.WhenAll(subs.Select(sub =>
            {
                var progress = new Progress<string>(s => _vm.FitStatus = $"AI fit ({sub}): " + s);
                return System.Threading.Tasks.Task.Run(() =>
                    Services.Fs8V2InferenceService.Run(data, sub, progress: ((IProgress<string>)progress).Report));
            }))).ToList();
            var tried = perSub.Select(r => $"{r.Substrate}: {r.Paths[0].Class} RMSE {r.Paths[0].MseFinal:0.00}").ToList();
            sw.Stop();
            if (DataChanged()) return;

            // a film on a metal (or other absorbing) substrate: the trained substrates can't represent it, and one
            // measurement can't pin down the metal -- the user defines it (or keeps the AI's estimate)
            var metalFrom = forceMetal ? perSub[0] : Services.Fs8V2InferenceService.MetalSubstrateSuspect(perSub);
            if (metalFrom != null && metalFrom.MetalSubstrateCandidates.Count > 0)
            {
                var (cancel, onMetal) = await ChooseMetalSubstrateAsync(metalFrom, perSub, data, forceMetal);
                if (cancel) { _vm.FitStatus = "AI fit cancelled."; return; }
                if (DataChanged()) return;
                if (onMetal != null)
                {
                    onMetal.SubstrateTrail = tried;
                    _userUnderlayer = null;
                    if (!await TakeForcedStructureAsync(onMetal)) return;
                    var metalPick = await AskLayersOnSubstrateAsync(onMetal, data);
                    if (DataChanged()) return;
                    _lastAiV2 = (onMetal, sw.Elapsed.TotalSeconds, data);
                    await ApplyAiPathAsync(metalPick);
                    await AutoMsaAfterAiAsync(null);
                    return;
                }
            }
            else if (forceMetal)
            {
                await ShowErrorAsync("AI fit", "This AI model has no film-on-metal experts (Assets\\ML\\fs8v2_stacks_si).");
                return;
            }

            // a clear winner is taken; Si vs glass within the clear ratio is the user's call (thin absorbers fit either)
            var (result, other) = Services.Fs8V2InferenceService.ChooseSubstrate(perSub);
            if (other != null)
            {
                var (chosen, metal) = await ChooseSubstrateAsync(result, other,
                    perSub.FirstOrDefault(r => r.Substrate == "si") is { MetalSubstrateCandidates.Count: > 0 });
                if (metal)
                {
                    // the user says it is on a metal (or other) substrate: define it, the film is refitted on it
                    var siRes = perSub.First(r => r.Substrate == "si");
                    var (cancelMetal, onMetal) = await ChooseMetalSubstrateAsync(siRes, perSub, data, forced: true);
                    if (cancelMetal || onMetal == null) { _vm.FitStatus = "AI fit cancelled."; return; }
                    if (DataChanged()) return;
                    onMetal.SubstrateTrail = tried;
                    _userUnderlayer = null;
                    if (!await TakeForcedStructureAsync(onMetal)) return;
                    var metalPick = await AskLayersOnSubstrateAsync(onMetal, data);
                    if (DataChanged()) return;
                    _lastAiV2 = (onMetal, sw.Elapsed.TotalSeconds, data);
                    await ApplyAiPathAsync(metalPick);
                    await AutoMsaAfterAiAsync(null);
                    return;
                }
                if (chosen == null) { _vm.FitStatus = "AI fit cancelled."; return; }
                tried.Add($"The fits were close: you chose {(chosen.Substrate == "si" ? "Si" : "glass / fused silica")}.");
                result = chosen;
            }
            if (subs.Length > 1) result.SubstrateTrail = tried;

            // the whole fit runs again on the user's glass: the thickness scan, LM and ladder all depend on the substrate
            (IMaterialModel Material, string Label)? glassUsed = null;
            if (result.Substrate is "glass" or "sio2" && await ChooseGlassAsync(result) is { } glass)
            {
                glassUsed = glass;
                sw.Start();
                var (glassFor, trail) = (result.Substrate, result.SubstrateTrail);
                var progress = new Progress<string>(s => _vm.FitStatus = $"AI fit ({glass.Label}): " + s);
                result = await System.Threading.Tasks.Task.Run(() => Services.Fs8V2InferenceService.Run(data, glassFor,
                    progress: ((IProgress<string>)progress).Report, substrateOverride: glass));
                result.SubstrateTrail = trail;
                result.SubstrateNote = $"Optical constants: {glass.Label}, defined by you (fixed).";
                sw.Stop();
            }
            if (DataChanged()) return;

            // the user's layer structure (right-click menu) replaces the AI's pick
            if (!await TakeForcedStructureAsync(result)) return;

            // just the result; the inference-vs-ladder explanation is on demand (AI button menu: Explain last AI fit)
            _lastAiV2 = (result, sw.Elapsed.TotalSeconds, data);
            _userUnderlayer = null;
            // a stack: the user defines its under-layer; one film graded by 0.5 or more in index: is there an under-layer?
            var pick = result.Paths[0].Base.IsStack ? await AskUnderlayerAsync(result, data)
                : await AskSecondLayerAsync(result, data, result.Paths[0], result.Substrate);
            if (DataChanged()) return;

            // Several samples loaded: the AI runs on each of them too; one structure for all (the most complex any
            // sample needed), then Auto MSA.
            string note = null;
            Dictionary<EllipsometryData, ModelObject> seeds = null;
            List<(Services.Fs8V2Path Path, Dictionary<EllipsometryData, ModelObject> Seeds, string From)> starts = null;
            if (OtherEllipsometrySamples(data).Count > 0)
            {
                (pick, note, seeds, starts) = await StructureForAllSamplesAsync(pick, result, glassUsed, data);
                if (DataChanged()) return;
            }

            if (starts is { Count: > 1 })
            {
                // The multi-sample fit lands in different minima from different samples' models (SiO2/SiNx map: 1.8 from
                // one, 12-42 from others), and one sample can't tell a stack's order apart: it runs from each starting
                // model (the chosen structure's best variants, and the mirrored order's for a stack) and the lowest joint
                // RMSE is kept.
                // every start runs side by side on copies (the live model untouched); only the best is then applied
                _vm.FitStatus = $"Multi-sample fit: trying {starts.Count} starting models in parallel...";
                var mses = await Task.WhenAll(starts.Select(st => session.TrialAutoMsaAsync(st.Path.Final, st.Seeds, System.Threading.CancellationToken.None)));
                if (DataChanged()) return;
                int bi = 0;
                for (int i = 1; i < mses.Length; i++)
                    if (Analysis.DecisionPrecision.Better(mses[i], mses[bi]) || !double.IsFinite(mses[bi])) bi = i;
                var runs = starts.Select((st, i) => $"{Services.Fs8V2InferenceService.ClassName(st.Path.Class)} from {st.From} {mses[i]:0.00}");
                string line = $"Multi-sample fit from {starts.Count} starting models: {string.Join(", ", runs)}.";
                await ApplyAiPathAsync(starts[bi].Path);
                await AutoMsaAfterAiAsync(note != null ? note + " " + line : line, starts[bi].Seeds);
            }
            else
            {
                await ApplyAiPathAsync(pick);
                await AutoMsaAfterAiAsync(note, seeds);
            }
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("AI fit failed", ex.Message);
        }
        finally
        {
            AiFitButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Substrate detection found Si and glass / fused silica fitting about equally well (within
    /// <see cref="Services.Fs8V2InferenceService.SubstrateClearRatio"/>): thin absorbing films fit either, so the user, who
    /// knows the substrate, picks: Si / Glass, plus Metal (<paramref name="allowMetal"/>: the export has film-on-metal
    /// experts; it takes the third button, so Esc leads to the metal prompt, which has its own Cancel). Returns the
    /// chosen result, or Metal = on a metal / other substrate; (null, false) = cancel.
    /// </summary>
    private async Task<(Services.Fs8V2Result Result, bool Metal)> ChooseSubstrateAsync(Services.Fs8V2Result a,
        Services.Fs8V2Result b, bool allowMetal)
    {
        var si = a.Substrate == "si" ? a : b;
        var glass = a.Substrate == "si" ? b : a;
        var dlg = new ContentDialog
        {
            Title = "Choose the substrate",
            Content = new TextBlock { Text = "The AI can't determine the substrate. Please choose one below.", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Si",
            SecondaryButtonText = "Glass",
            CloseButtonText = allowMetal ? "Metal..." : "Cancel",
            // the lower RMSE is the default button
            DefaultButton = a == si ? ContentDialogButton.Primary : ContentDialogButton.Secondary,
            XamlRoot = XamlRoot,
        };
        return await dlg.ShowAsync() switch
        {
            ContentDialogResult.Primary => (si, false),
            ContentDialogResult.Secondary => (glass, false),
            _ => (null, allowMetal),
        };
    }

    /// <summary>
    /// The data look like a film on a metal (or other absorbing) substrate: a film on a bulk metal with the metal's optics
    /// free fits far better than anything on Si or glass (<see cref="Services.Fs8V2InferenceService.MetalSubstrateRatio"/>),
    /// or the user asked for it (<paramref name="forced"/>). The user picks the substrate (library or saved layer) and the
    /// AI refits the film on it, its optics fixed; or keeps the AI's estimate of the metal; or says it is on Si / glass.
    /// Returns Cancel = stop the AI fit; Result = the fit on the substrate, null = go on with the normal pick.
    /// </summary>
    private async Task<(bool Cancel, Services.Fs8V2Result Result)> ChooseMetalSubstrateAsync(Services.Fs8V2Result from,
        IReadOnlyList<Services.Fs8V2Result> perSub, EllipsometryData data, bool forced)
    {
        var est = from.MetalSubstrate;
        var bestNormal = perSub.OrderBy(r => r.Paths[0].MseFinal).First();
        string sub = bestNormal.Substrate switch { "si" => "Si", "sio2" => "fused silica", _ => "glass" };
        string text = forced
            ? "Choose your substrate material, or use the AI's estimate."
            : "This looks like a metal substrate. Choose your substrate material, or use the AI's estimate.";
        var dlg = new ContentDialog
        {
            Title = forced ? "Define the metal" : "Metal substrate?",
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Choose material...",
            SecondaryButtonText = est != null ? "Use AI estimate" : "",
            CloseButtonText = forced ? "Cancel" : $"No, use {sub}",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        var answer = await dlg.ShowAsync();
        (IMaterialModel Material, string Label) substrate;
        if (answer == ContentDialogResult.Primary)
        {
            if (await LoadMaterialAsync(LayerFactory.FromFileKind) is not { } chosen || chosen.Material is EMAModel)
                return (forced, null);
            substrate = (chosen.Material, string.IsNullOrWhiteSpace(chosen.Label) ? "Your substrate" : chosen.Label);
        }
        else if (answer == ContentDialogResult.Secondary)
            substrate = (Services.Fs8V2InferenceService.EstimatedSubstrate(from), "Metal substrate (AI estimate)");
        else return (forced, null);

        var progress = new Progress<string>(s => _vm.FitStatus = $"AI fit ({substrate.Label}): " + s);
        var r = await Task.Run(() => Services.Fs8V2InferenceService.RunOnSubstrate(data, from, substrate.Material, substrate.Label,
            progress: ((IProgress<string>)progress).Report));
        return (false, r);
    }

    /// <summary>
    /// The AI found a glass or SiO2 substrate, and its own are book values (soda-lime glass, fused silica). A default glass
    /// is used without asking; otherwise the user chooses one (a library material or a saved layer, which the checkbox can
    /// make the default) or keeps the AI's prediction. Returns the glass to refit on; null keeps the prediction.
    /// </summary>
    private async Task<(IMaterialModel Material, string Label)?> ChooseGlassAsync(Services.Fs8V2Result result)
    {
        if (Services.AiGlassDefault.Load() is { } saved) return saved;

        var pick = result.Paths[0];
        string name = result.Substrate == "sio2" ? "fused silica (SiO2)" : "soda-lime glass";
        var remember = new CheckBox { Content = "Use this glass as the default (change it in Settings)" };
        var dlg = new ContentDialog
        {
            Title = "Define the glass substrate",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"The AI predicts a {name} substrate and used book values for it. Its best model that way: " +
                               $"{PathTitle(pick)}, RMSE {pick.MseFinal:0.00}.\n\n" +
                               "Glasses differ, and the substrate's optical constants change the film's results. Choose your " +
                               "glass (a library material or your saved layer) and the AI refits with its optical constants fixed.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    remember,
                },
            },
            PrimaryButtonText = "Choose glass...",
            CloseButtonText = "Use the AI's prediction",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
        if (await LoadMaterialAsync(LayerFactory.FromFileKind) is not { } chosen || chosen.Material is EMAModel) return null;

        string label = string.IsNullOrWhiteSpace(chosen.Label) ? "Your glass" : chosen.Label;
        if (remember.IsChecked == true) Services.AiGlassDefault.Save(chosen.Material, label);
        return (chosen.Material, label);
    }

    /// <summary>
    /// The AI picked a two-layer stack: one measurement can't pin down the buried layer's optical constants, so the user
    /// is asked to define them (library material or a saved layer); the stack is then refitted with them FIXED -- only
    /// that layer's thickness is fitted. Declined: the AI's under-layer (or the matched thermal SiO2) stays, also fixed.
    /// Returns the path to apply; a refit becomes the result's pick (the original stays as an alternative).
    /// </summary>
    private async Task<Services.Fs8V2Path> AskUnderlayerAsync(Services.Fs8V2Result result, EllipsometryData data)
    {
        var pick = result.Paths[0];
        var (_, bot) = Services.Fs8V2InferenceService.StackLayers(pick.Final);
        bool sio2 = bot?.Name?.StartsWith("SiO2 thermal, library", StringComparison.Ordinal) == true;
        string text =
            $"The AI found a two-layer stack: {Services.Fs8V2InferenceService.ClassName(pick.Class)}, " +
            $"{Services.Fs8V2InferenceService.ThicknessText(pick.Final)} (top / bottom).\n\n" +
            "One measurement can't reliably determine the optical constants of the buried layer. Define them (a library " +
            "material or your saved layer) and the AI refits with them fixed: only that layer's thickness is fitted.\n\n" +
            (sio2 ? "The AI's under-layer matches thermal SiO2, so the library thermal SiO2 is used if you keep it."
                  : "If you skip this, the AI's estimate of the under-layer is used (fixed).");
        var dlg = new ContentDialog
        {
            Title = "Define the under-layer",
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Choose under-layer...",
            CloseButtonText = sio2 ? "Keep thermal SiO2" : "Use the AI's estimate",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return pick;
        if (await LoadMaterialAsync(LayerFactory.FromFileKind) is not { } chosen) return pick;

        string label = string.IsNullOrWhiteSpace(chosen.Label) ? "Your layer" : chosen.Label;
        _userUnderlayer = (chosen.Material, label);
        var progress = new Progress<string>(s => _vm.FitStatus = "AI fit: " + s);
        var report = (Action<string>)((IProgress<string>)progress).Report;
        // the structure the user chose (AI fit with layer structure) stays: only it is refitted, the top layer isn't re-chosen
        bool forced = pick.Class == _forcedStructure;
        var p = await Task.Run(() => forced
            ? Services.Fs8V2InferenceService.RefitStackWithUnderlayer(data, result, pick, chosen.Material, label, progress: report)
            : Services.Fs8V2InferenceService.RefitStacksWithUnderlayer(data, result, chosen.Material, label, report));
        if (forced) p.Trail.Add($"Layer structure chosen by you: {Services.Fs8V2InferenceService.ClassName(pick.Class)}.");
        result.Paths.Insert(0, p);
        result.Best = p.Base;
        (result.Final, result.MseBase, result.MseFinal, result.Trail, result.Ladder) = (p.Final, p.MseBase, p.MseFinal, p.Trail, p.Ladder);
        return p;
    }

    /// <summary>
    /// The AI picked one film whose index changes by <see cref="Services.Fs8V2InferenceService.SecondLayerDeltaN"/> or more
    /// from top to bottom (user rule: that much grading is most likely two films; Ta2O5 on SiO2 on an opaque Al came out as
    /// one graded Cauchy). The user is asked whether there is an under-layer: defined, the film is refitted as two layers on
    /// it (its optical constants fixed, both thicknesses fitted); declined, the graded film stays. Returns the path to apply;
    /// a refit becomes the result's pick (the graded film stays as an alternative).
    /// </summary>
    private async Task<Services.Fs8V2Path> AskSecondLayerAsync(Services.Fs8V2Result result, EllipsometryData data,
        Services.Fs8V2Path pick, string substrateKey)
    {
        double dn = Services.Fs8V2InferenceService.GradingDeltaN(pick);
        if (dn < Services.Fs8V2InferenceService.SecondLayerDeltaN) return pick;
        string text =
            $"The AI's best model is one {Services.Fs8V2InferenceService.ClassName(pick.Class)} layer " +
            $"({Services.Fs8V2InferenceService.ThicknessText(pick.Final)}, RMSE {pick.MseFinal:0.00}) whose index changes by " +
            $"{dn:0.00} from top to bottom. A change that large usually means two layers: a film on an under-layer.\n\n" +
            "Is there an under-layer? Define it (a library material or your saved layer) and the AI refits two layers, with " +
            "the under-layer's optical constants fixed and both thicknesses fitted.";
        var dlg = new ContentDialog
        {
            Title = "Two layers?",
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Define the under-layer...",
            CloseButtonText = "Keep one graded layer",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        pick.Trail.Add($"Second layer? The film's index changes by {dn:0.00} from top to bottom (at 633 nm; " +
                       $"{Services.Fs8V2InferenceService.SecondLayerDeltaN:0.0} or more): you were asked for an under-layer.");
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || await LoadMaterialAsync(LayerFactory.FromFileKind) is not { } chosen)
        {
            pick.Trail.Add("You kept the single graded layer.");
            return pick;
        }

        string label = string.IsNullOrWhiteSpace(chosen.Label) ? "Your layer" : chosen.Label;
        _userUnderlayer = (chosen.Material, label);
        var progress = new Progress<string>(s => _vm.FitStatus = "AI fit: " + s);
        var p = await Task.Run(() => Services.Fs8V2InferenceService.RefitFilmOnUnderlayer(data, result, pick,
            chosen.Material, label, substrateKey, progress: ((IProgress<string>)progress).Report));
        result.Paths.Insert(0, p);
        result.Best = p.Base;
        (result.Final, result.MseBase, result.MseFinal, result.Trail, result.Ladder) = (p.Final, p.MseBase, p.MseFinal, p.Trail, p.Ladder);
        return p;
    }

    /// <summary>The AI fit on the user's substrate picked its model: two films ask for the under-layer (as a stack on Si),
    /// one film whose index changes strongly asks whether there is one.</summary>
    private Task<Services.Fs8V2Path> AskLayersOnSubstrateAsync(Services.Fs8V2Result onSubstrate, EllipsometryData data) =>
        onSubstrate.Paths[0].Base.IsStack ? AskUnderlayerAsync(onSubstrate, data)
            : AskSecondLayerAsync(onSubstrate, data, onSubstrate.Paths[0], "metal");

    /// <summary>The loaded ellipsometry samples other than the one holding <paramref name="data"/>.</summary>
    private static List<Data.SampleEntry> OtherEllipsometrySamples(EllipsometryData data) =>
        Services.AppServices.Analysis.Store.Samples
            .Where(s => !s.IsIntensity && s.Data != null && !ReferenceEquals(s.Data, data)).ToList();

    /// <summary>
    /// Multi-sample AI fit: the AI runs on every other loaded sample (same substrate decision, same glass, no prompts,
    /// concurrently) and its pick is compared with this sample's. The same structure everywhere (class and the fitted
    /// terms the ladder added): this sample's pick. Otherwise the structure the AI chose most often (ties: the more complex
    /// one), in its variant with the most fitted terms — the other samples fit it too, with its extra terms free. Returns
    /// the path to apply to all samples, a status note, the per-sample seeds and the stack's mirror (for the order check).
    /// </summary>
    private async Task<(Services.Fs8V2Path Path, string Note, Dictionary<EllipsometryData, ModelObject> Seeds,
        List<(Services.Fs8V2Path Path, Dictionary<EllipsometryData, ModelObject> Seeds, string From)> Starts)> StructureForAllSamplesAsync(Services.Fs8V2Path pick,
        Services.Fs8V2Result activeResult, (IMaterialModel Material, string Label)? glass, EllipsometryData data)
    {
        string substrate = activeResult.Substrate;
        var results = new System.Collections.Concurrent.ConcurrentDictionary<EllipsometryData, Services.Fs8V2Result>();
        results[data] = activeResult;
        var others = OtherEllipsometrySamples(data);
        string forced = _forcedStructure;   // the user's structure applies to every sample
        var under = _userUnderlayer;        // and the user's under-layer
        int done = 0;
        var picks = await Task.WhenAll(others.Select(smp => Task.Run(() =>
        {
            Services.Fs8V2Path path = null;
            try
            {
                var r = Services.Fs8V2InferenceService.Run(smp.Data, substrate, substrateOverride: glass);
                results[smp.Data] = r;
                path = (forced != null ? r.Paths.FirstOrDefault(p => p.Class == forced) : null) ?? r.Paths[0];
                // the user's under-layer is known: this sample's stack of the chosen top layer is refitted on it (its
                // optics fixed), not the AI's own estimate -- or its single film of that class, refitted as two layers on
                // it (the under-layer the user gave after a large index grading)
                if (under is { } u && r.Paths.FirstOrDefault(p => p.Class == pick.Class) is { } same)
                {
                    path = same.Base.IsStack
                        ? Services.Fs8V2InferenceService.RefitStackWithUnderlayer(smp.Data, r, same, u.Material, u.Label)
                        : Services.Fs8V2InferenceService.RefitFilmOnUnderlayer(smp.Data, r, same, u.Material, u.Label, substrate);
                    r.Paths.Insert(0, path);
                }
            }
            catch (Exception ex) { Services.AppLog.Error($"AI fit on {smp.Label} failed", ex); }
            int k = System.Threading.Interlocked.Increment(ref done);
            DispatcherQueue.TryEnqueue(() => _vm.FitStatus = $"AI fit: other samples {k}/{others.Count}...");
            return (Sample: smp, Path: path);
        })));
        // on a known under-layer only models built on it count (a sample whose refit failed keeps no vote or start)
        bool OnUserLayer(Services.Fs8V2Path p) => under == null
            || Services.Fs8V2InferenceService.StackLayers(p.Final).Bottom?.Name?.Contains("your layer", StringComparison.Ordinal) == true;
        picks = picks.Where(x => x.Path != null && OnUserLayer(x.Path)).ToArray();

        // The structure = the model class plus the terms the ladder switched on (roughness, grading, ...): its fitted keys.
        static HashSet<string> FitKeys(Services.Fs8V2Path p) =>
            Optimization.Optimize.CollectAllParamsForModel(p.Final).Where(kv => kv.Value.Ref.Fit).Select(kv => kv.Key).ToHashSet();
        static int FitCount(Services.Fs8V2Path p) => FitKeys(p).Count;
        var all = picks.Select(x => (Label: x.Sample.Label, x.Path)).Prepend((Label: "this sample", Path: pick)).ToList();
        // each sample's own AI fit seeds its per-sample thicknesses (a scan can land on another fringe order)
        var seeds = picks.ToDictionary(x => x.Sample.Data, x => x.Path.Final);
        seeds[data] = pick.Final;
        // The chosen stack's mirror (same two parameterized films, the other order), with each sample's own fit of it as
        // its seed: the multi-sample fit decides the order (not for a structure the user chose).
        // Starting models for the multi-sample fit: the chosen variant first, then the chosen structure's next-best variant
        // from another sample, then (a stack) the mirrored order's two best variants — each sample seeded from its own AI
        // fit of that structure. The user's forced structure: that structure's variants only.
        var labelOf = others.ToDictionary(o => o.Data, o => o.Label);
        labelOf[data] = "this sample";
        List<(Services.Fs8V2Path, Dictionary<EllipsometryData, ModelObject>, string)> Mirror(Services.Fs8V2Path chosen)
        {
            var list = new List<(Services.Fs8V2Path, Dictionary<EllipsometryData, ModelObject>, string)>();
            void Add(string cls, Services.Fs8V2Path first, int max)
            {
                var variants = results.Select(kv => (Data: kv.Key, Path: kv.Value.Paths.FirstOrDefault(p => p.Class == cls && p.NotClass == null && OnUserLayer(p))))
                    .Where(x => x.Path != null)
                    .OrderByDescending(x => ReferenceEquals(x.Path, first)).ThenByDescending(x => FitCount(x.Path)).ThenBy(x => x.Path.MseFinal)
                    .Take(max).ToList();
                if (first != null && variants.All(v => !ReferenceEquals(v.Path, first)))
                    variants.Insert(0, (seeds.Keys.FirstOrDefault(d => ReferenceEquals(seeds[d], first.Final)) ?? data, first));
                var clsSeeds = seeds.ToDictionary(kv => kv.Key,
                    kv => results.TryGetValue(kv.Key, out var r) && r.Paths.FirstOrDefault(p => p.Class == cls && OnUserLayer(p)) is { } cp ? cp.Final : kv.Value);
                foreach (var v in variants.Take(max))
                    list.Add((v.Path, clsSeeds, labelOf.TryGetValue(v.Data, out var lb) ? lb : "a sample"));
            }

            Add(chosen.Class, chosen, 2);
            // the mirrored order has no place on a known under-layer
            if (forced == null && under == null && chosen.Base.IsStack && Services.Fs8V2InferenceService.OrderMirror(chosen.Class) is { } mc)
                Add(mc, null, 2);
            return list;
        }

        var keys = FitKeys(pick);
        if (all.All(x => x.Path.Class == pick.Class && FitKeys(x.Path).SetEquals(keys)))
            return (pick, $"AI: the same model ({PathTitle(pick)}) for all {all.Count} samples.", seeds, Mirror(pick));

        // The structure the AI chose most often (user rule: not whichever sample is first), ties to the more complex
        // structure; within it, the variant with the most fitted terms (its add-ons free on every sample), ties to the
        // lower RMSE.
        var group = all.GroupBy(x => x.Path.Class)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Max(x => x.Path.Level))
            .ThenByDescending(g => g.Max(x => FitCount(x.Path)))
            .First();
        var most = group.OrderByDescending(x => FitCount(x.Path)).ThenBy(x => x.Path.MseFinal).First();
        string votes = string.Join(", ", all.GroupBy(x => x.Path.Class).OrderByDescending(g => g.Count())
            .Select(g => $"{Services.Fs8V2InferenceService.ClassName(g.Key)} ×{g.Count()}"));
        return (most.Path, $"AI picks: {votes}; using the most frequent, its most complete variant ({PathTitle(most.Path)}, from {most.Label}) for all.",
            seeds, Mirror(most.Path));
    }

    /// <summary>After an AI fit with several samples loaded: the multi-sample fit, at once (thickness per sample, then the
    /// parameters that differ between samples).</summary>
    private async Task<double> AutoMsaAfterAiAsync(string note, Dictionary<EllipsometryData, ModelObject> seeds = null)
    {
        var session = Services.AppServices.Analysis;
        if (session.Store.Samples.Count(s => !s.IsIntensity && s.Data != null) < 2) return double.NaN;
        var dq = DispatcherQueue;
        // a stack of two parameterized films (Cauchy on Tauc-Lorentz or the reverse): the samples together fit the
        // under-layer's optics too
        int freed = session.FreeAiStackOptics();
        if (freed > 0) note = (note != null ? note + " " : "") + "Both layers' optics are fitted.";
        MsaSearchResult r;
        try
        {
            r = await session.AutoMsaAsync(t => dq.TryEnqueue(() => _vm.FitStatus = "Auto MSA: " + t), System.Threading.CancellationToken.None, seeds);
        }
        catch (OperationCanceledException)
        {
            _vm.FitStatus = "Multi-sample fit stopped.";   // data was measured or opened meanwhile: it loads now
            return double.NaN;
        }
        if (r == null) return double.NaN;
        _vm.FitStatus = (note != null ? note + " " : "") +
                        $"Multi-sample fit: per sample thickness{(r.Added.Count > 0 ? ", " + string.Join(", ", r.Added) : "")}; " +
                        $"RMSE {r.MseBefore:F2} → {r.MseAfter:F2}.";
        RefreshMsaTable();
        return r.MseAfter;
    }

    /// <summary>The last v2 AI fit and the data it ran on, for "Explain last AI fit".</summary>
    private (Services.Fs8V2Result Result, double Seconds, EllipsometryData Data)? _lastAiV2;

    /// <summary>Applies an AI path's model, then runs the normal Fit (same as the Fit button) so the final model,
    /// its fitted curves and results are what's on screen.</summary>
    private async System.Threading.Tasks.Task ApplyAiPathAsync(Services.Fs8V2Path path)
    {
        string desc = $"AI: {PathTitle(path)}";
        var session = Services.AppServices.Analysis;
        session.ApplyAiModel(path.Final.DeepClone<ModelObject>(), desc);
        // With several samples loaded the multi-sample fit follows (thickness per sample, seeded from each sample's own
        // AI fit); a normal fit first would force one thickness on every sample, which wrecks a stack (SiO2/SiNx map:
        // 2.6 → 378, the joint fit then stuck at 12-42 instead of ~2).
        bool multi = session.Store.Samples.Count(x => !x.IsIntensity && x.Data != null) > 1;
        bool fitted = !multi && _vm.FitCommand.CanExecute(null);
        if (fitted)
            await _vm.FitCommand.ExecuteAsync(null);

        // What else the AI thought might work: the report weighs how many candidates fit nearly as well as the pick
        // (for the data the AI ran on only).
        if (_lastAiV2 is { } last)
            session.SetAiAlternatives(last.Result.Paths.Where(p => p.NotClass == null && p.Class != path.Class)
                .Select(p =>
                {
                    var (d, n) = FilmSenseStudio.Analysis.AnalysisSession.AnswerOf(p.Final);
                    return new FilmSenseStudio.Analysis.AiAlternative(PathTitle(p), p.MseFinal, p.Level, false, d, n);
                })
                .Append(new FilmSenseStudio.Analysis.AiAlternative(PathTitle(path), session.ComputeCurrentMse(), path.Level, true))
                .ToList(), last.Data);
        Services.AppServices.Analysis.RelabelLatestSnapshot("After fit", $"AI result ({PathTitle(path)})");
        // with no fit run, the status before is about the old model
        _vm.FitStatus = fitted ? $"{desc} -- {_vm.FitStatus}" : desc;
    }

    /// <summary>AI button menu: the last AI fit's inference vs ladder report; may switch to the runner-up path.</summary>
    private async void AiExplain_Click(object sender, RoutedEventArgs e)
    {
        if (_lastAiV2 is not { } last)
        {
            await ShowErrorAsync("Explain AI fit", "Run the AI fit first.");
            return;
        }
        // its models were fitted to the data it ran on
        if (!AiDataLoaded(last.Data))
        {
            await ShowErrorAsync("Explain AI fit", "The last AI fit was on data that is no longer loaded. Run the AI fit again.");
            return;
        }
        var chosen = await ShowAiV2ReportAsync(last.Result, last.Seconds);
        if (chosen == null) return;
        if (!AiDataLoaded(last.Data)) { _vm.FitStatus = "AI model not applied: the data changed."; return; }
        try
        {
            await ApplyAiPathAsync(chosen);
            // several samples: the multi-sample fit, as after the AI fit (ApplyAiPathAsync fits one sample only)
            await AutoMsaAfterAiAsync($"AI: {PathTitle(chosen)}.");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("AI fit failed", ex.Message);
        }
    }

    /// <summary>"Cauchy + Urbach tail (kAmp) + Index grading, 52.4 nm": the class plus the steps the ladder kept.</summary>
    private static string PathTitle(Services.Fs8V2Path p)
    {
        var kept = new List<string>();
        foreach (var s in p.Ladder)
            if (s.Decision?.StartsWith("ADDED") == true) kept.Add(s.Step);
            else if (s.Decision?.StartsWith("REMOVED") == true) kept.Remove(s.Step);
        return string.Join(" + ", new[] { Services.Fs8V2InferenceService.ClassName(p.Class) }.Concat(kept)) +
               $", {Services.Fs8V2InferenceService.ThicknessText(p.Final)}";
    }

    /// <summary>
    /// The AI explanation: (1) what the network inferred for each class (its optical constants and complexities, the Fit
    /// Diff at those values and after thickness scan + LM); (2) each class's ladder (every step tried on top of the
    /// AI's model: seed, fitted value, RMSE before -> after, decision); (3) all thickness candidates, collapsed.
    /// Returns the path the user switches to (the runner-up, or the pick back), or null to leave the model as is.
    /// </summary>
    private async System.Threading.Tasks.Task<Services.Fs8V2Path> ShowAiV2ReportAsync(Services.Fs8V2Result r, double seconds)
    {
        Func<string, string> S = Services.Fs8V2InferenceService.ClassName;
        var root = new StackPanel { Spacing = 6 };
        var muted = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var accent = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        var normal = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

        TextBlock Heading(string s) => new()
        {
            Text = s, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 2),
            TextWrapping = TextWrapping.Wrap,
        };
        TextBlock Note(string s) => new() { Text = s, FontSize = 11, Foreground = muted, TextWrapping = TextWrapping.Wrap };
        UIElement Table(string[] headers, IEnumerable<(string[] Cells, bool Strong, bool Dim)> rows)
        {
            var g = new Grid { ColumnSpacing = 16, RowSpacing = 3 };
            foreach (var _ in headers) g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            int row = 0;
            void Put(string[] cells, Action<TextBlock> style)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int c = 0; c < cells.Length; c++)
                {
                    var tb = new TextBlock { Text = cells[c] ?? "", FontSize = 12, IsTextSelectionEnabled = true };
                    style(tb);
                    Grid.SetRow(tb, row);
                    Grid.SetColumn(tb, c);
                    g.Children.Add(tb);
                }
                row++;
            }
            Put(headers, tb => { tb.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; tb.Foreground = muted; });
            foreach (var (cells, strong, dim) in rows)
                Put(cells, tb =>
                {
                    if (strong) { tb.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; tb.Foreground = accent; }
                    else if (dim) tb.Foreground = muted;
                });
            return g;
        }

        var pick = r.Paths[0];
        var runnerUp = r.Paths.Count > 1 ? r.Paths[1] : null;
        root.Children.Add(new TextBlock
        {
            Text = $"Pick: {PathTitle(pick)}    RMSE {pick.MseFinal:0.00}",
            FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(Note($"RMSE = the app's N,C,S MSE. Every class runs its own ladder; the simplest class (with its " +
                              $"complexities) is kept unless a more complex class's final RMSE (+1, the noise floor) is at least 35 % lower per complexity level climbed (two levels: 58 %); a two-layer stack counts as its layers' levels + 2 (Cauchy on Tauc-Lorentz: 3, metal on Cauchy or SiO2: 4); a class that stopped being itself in the fit (a metal gone soft or thick) can't be picked. {seconds:0.0} s."));

        // 1. what the AI inferred
        root.Children.Add(Heading("1. What the AI inferred"));
        root.Children.Add(Note($"Substrate: {r.Substrate}" + (r.SubstrateTrail.Count > 0
            ? " (detected: the best fit of " + string.Join(";  ", r.SubstrateTrail) + ")" : " (chosen from the menu)")
            + (r.SubstrateNote != null ? ". " + r.SubstrateNote : "")));
        if (r.RouterProb.Count > 0)
            root.Children.Add(Note("Router (the network's class vote; the pick itself is by physics): " + string.Join("   ",
                r.RouterProb.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value:P0}"))));
        var aiRows = new List<(string[], bool, bool)>();
        foreach (var (cls, pred) in r.Predicted)
        {
            var top = r.Candidates.Where(c => c.Class == cls && c.Rank == 1 && c.RankBot <= 1).FirstOrDefault();
            var path = r.Paths.FirstOrDefault(p => p.Class == cls);
            string optics = string.Join("  ", pred.Where(kv => !Services.Fs8V2InferenceService.IsComplexity(kv.Key))
                .Select(kv => $"{kv.Key} {kv.Value:G4}"));
            string cx = string.Join("  ", pred.Where(kv => Services.Fs8V2InferenceService.IsComplexity(kv.Key))
                .Select(kv => $"{Services.Fs8V2InferenceService.Label(kv.Key)} {Services.Fs8V2InferenceService.Fmt(kv.Key, kv.Value)}"));
            aiRows.Add((new[]
            {
                S(cls), top == null ? "" : top.IsStack ? $"{top.ThicknessAi:0.0} / {top.ThicknessAiBot:0.0} nm" : $"{top.ThicknessAi:0.0} nm", optics, cx,
                top == null ? "" : $"{top.MseAi:0.00}",
                path == null ? "" : $"{path.MseBase:0.00}",
            }, cls == pick.Class, false));
        }
        root.Children.Add(Table(new[] { "Class", "Thickness (top 1)", "Optical constants", "Complexities (network)", "RMSE as inferred", "after d-scan + LM" }, aiRows));
        root.Children.Add(Note("The network's complexity values are guidance only: below their floors (0.5 nm / 0.5 %) they count as " +
                               "absent, and the ladder decides by LM."));

        // 2. the ladder, per class
        root.Children.Add(Heading("2. Ladder: each step LM-fitted on top of the AI model; kept if it cuts the RMSE by 25 % (roughness + grading together: 50 %)"));
        foreach (var path in r.Paths)
        {
            root.Children.Add(new TextBlock
            {
                Text = $"{(path == pick ? "PICK:  " : "")}{PathTitle(path)}    RMSE {path.MseBase:0.00} -> {path.MseFinal:0.00}" + (path.NotClass != null ? $"    (not a {path.Class} any more: {path.NotClass})" : ""),
                FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0),
                Foreground = path == pick ? accent : normal, TextWrapping = TextWrapping.Wrap,
            });
            var rows = path.Ladder.Where(s => s.Seed != null || s.Decision.StartsWith("REMOVED")).Select(s => (new[]
            {
                s.Step, s.Seed ?? "", s.Fitted ?? "", $"{s.MseBefore:0.00} -> {s.MseAfter:0.00}", s.Decision,
            }, s.Decision.StartsWith("ADDED"), s.Decision.StartsWith("rejected"))).ToList();
            if (rows.Count == 0) root.Children.Add(Note("No steps tried."));
            else root.Children.Add(Table(new[] { "Step", "Seed", "Fitted", "RMSE", "Decision" }, rows));
            var skipped = path.Ladder.Where(s => s.Seed == null && s.Decision.StartsWith("not eligible: "))
                .Select(s => $"{s.Step} ({s.Decision["not eligible: ".Length..]})").ToList();
            if (skipped.Count > 0) root.Children.Add(Note("Not tried: " + string.Join("; ", skipped)));
        }

        // 3. every thickness candidate, collapsed
        var cand = new System.Text.StringBuilder();
        foreach (var c in r.Candidates)
            cand.AppendLine((c.IsStack
                ? $"{S(c.Class),-24} #{c.Rank}x{c.RankBot} p={c.Probability:0.00}  d {c.ThicknessAi,7:0.0}/{c.ThicknessAiBot,-7:0.0} -> {c.ThicknessScan,7:0.0}/{c.ThicknessScanBot,-7:0.0} nm   "
                : $"{S(c.Class),-24} #{c.Rank} p={c.Probability:0.00}  d {c.ThicknessAi,7:0.0} -> {c.ThicknessScan,7:0.0} nm   ") +
                            $"RMSE {c.MseAi,7:0.00} -> {c.MseScan,6:0.00}{(double.IsNaN(c.MseFit) ? "" : $" -> {c.MseFit,6:0.00}")}");
        root.Children.Add(new Expander
        {
            Header = $"All thickness candidates ({r.Candidates.Count}): AI -> thickness scan -> LM",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0),
            Content = new TextBlock { Text = cand.ToString(), FontFamily = Services.AppFonts.Mono, FontSize = 12, IsTextSelectionEnabled = true },
        });

        var dlg = new ContentDialog
        {
            Title = "AI fit: inference vs ladder",
            Content = new ScrollViewer
            {
                MaxHeight = 620,
                Content = root,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Auto,
            },
            // the pick is already applied: offer the runner-up (and the pick back, after switching)
            PrimaryButtonText = runnerUp == null ? "" : $"Use {S(runnerUp.Class)} instead ({runnerUp.MseFinal:0.00})",
            SecondaryButtonText = $"Use {S(pick.Class)} ({pick.MseFinal:0.00})",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 1200.0;
        var res = await dlg.ShowAsync();
        return res == ContentDialogResult.Primary ? runnerUp : res == ContentDialogResult.Secondary ? pick : null;
    }

    private async void AiFit_Click(object sender, RoutedEventArgs e)
    {
        var session = Services.AppServices.Analysis;
        if (session.MeasuredData == null)
        {
            await ShowErrorAsync("AI fit", "Load or simulate FS-8 data first — the AI predicts a model from measured N/C/S data.");
            return;
        }

        // the physics-trained v2 experts + the ladder (inference-vs-ladder report) wherever that substrate has them
        // left-click: detect the substrate (every substrate with a v2 model runs; the best fit wins)
        if (Services.Fs8V2InferenceService.Substrates.Any(Services.Fs8V2InferenceService.IsAvailable))
            await RunAiFitV2Async(null);
        else
            await ShowErrorAsync("AI fit", "No AI models are installed.");
    }

    private async void OpenFsData_Click(object sender, RoutedEventArgs e)
    {
        // Multi-select: one file opens as usual; several files open the first as the primary dataset
        // and append the rest as samples (the same flow as the Append button), entering MSA directly.
        // During the tutorial open step, use a Win32 picker so we can start in the installed Examples folder.
        List<string> paths;
        if (Services.AppServices.Tutorials.PreferExamplesFolderForOpen)
        {
            string folder = TutorialSampleStore.TransparentFilmFolder;
            System.IO.Directory.CreateDirectory(folder);
            IntPtr hwnd = App.MainWindow is null
                ? IntPtr.Zero
                : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            paths = NativeOpenFileDialog.PickFiles(
                hwnd,
                folder,
                "Open FS Data — Examples",
                ".fs", ".txt", ".dat", ".bin").ToList();
        }
        else
        {
            paths = await PickFilesAsync(".fs", ".txt", ".dat", ".bin");
        }

        if (paths.Count == 0) return;
        var path = paths[0];
        await EndRunningOperationAsync();
        try
        {
            // Route by format: mapping files (FS translation data or Psi/Intensity maps) open the
            // wafer map; plain Film Sense files load as usual.
            if (SystemModel.InstrumentMatrixParser.IsInstrumentMatrixFile(path))
            {
                await OpenSystemModelFileAsync(path);
                return;
            }
            if (Analysis.MuellerFile.IsMuellerFile(path))
                Services.AppServices.Analysis.OpenMuellerFile(path);
            else if (Analysis.FsMapDataParser.IsMapFile(path) || Analysis.PsiMapDataParser.IsPsiMapFile(path))
                Services.AppServices.Analysis.OpenMapData(path);
            else
                Services.AppServices.Analysis.OpenFsData(path);

            if (paths.Count > 1)
            {
                int added = Services.AppServices.Analysis.AppendFsData(paths.Skip(1));
                await NotifySkippedAppendsAsync(added, paths.Count - 1);
            }

            Services.AppServices.Tutorials.NotifyDataOpened(path);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Open FS Data failed", ex.Message);
            return;
        }

        await MaybeOfferFormatUpgradeAsync(path, ".fs", "data");
    }

    /// <summary>Data opened while a fit or another operation runs: that operation stops first (as its Cancel stops it) and
    /// the data loads once it has ended, instead of changing the data and samples under it.</summary>
    private async Task EndRunningOperationAsync()
    {
        var session = Services.AppServices.Analysis;
        if (!session.IsBusy) return;
        _vm.FitStatus = "Stopping the running fit…";
        await session.EndOperationAsync();
    }

    private async void AppendReflectance_Click(object sender, RoutedEventArgs e)
    {
        var paths = await PickFilesAsync(".txt");
        if (paths.Count == 0) return;
        await EndRunningOperationAsync();
        try
        {
            int added = Services.AppServices.Analysis.AppendReflectanceData(paths);
            if (added == 0)
                await ShowErrorAsync("Append Transmission failed",
                    "No transmission data was read from the selected file(s). Film Sense transmission files carry the transmission in their Intensity column.");
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Append Transmission failed", ex.Message);
        }
    }

    private async void AppendFsData_Click(object sender, RoutedEventArgs e)
    {
        // Same formats as Open FS Data: FS text, binary dynamic (.bin/.dat).
        var paths = await PickFilesAsync(".fs", ".txt", ".dat", ".bin");
        if (paths.Count == 0) return;
        await EndRunningOperationAsync();
        try
        {
            int added = Services.AppServices.Analysis.AppendFsData(paths);
            await NotifySkippedAppendsAsync(added, paths.Count);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Append FS Data failed", ex.Message);
        }
    }

    /// <summary>Reports files an append could not read (previously they were skipped silently).</summary>
    private async Task NotifySkippedAppendsAsync(int added, int picked)
    {
        int skipped = picked - added;
        if (skipped <= 0) return;
        await ShowErrorAsync("Append FS Data",
            $"{skipped} of {picked} file(s) could not be appended. Appendable formats: Film Sense data " +
            "(text) and Film Sense dynamic files (a time series appends as its last point). " +
            "Transmission-only files append via “Append Transmission Data” instead.");
    }

    private async void OpenModel_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFileAsync(".mod", ".json", ".txt");
        if (path == null) return;
        try
        {
            if (FsModelFile.IsFsModel(path))
            {
                await OpenFsModelAsync(path);   // FS-1 models keep their .txt name: the instrument reads them
                return;
            }
            _vm.OpenModel(path);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Open model failed", ex.Message);
            return;
        }
        await MaybeOfferFormatUpgradeAsync(path, ".mod", "model");
    }

    /// <summary>
    /// Opens an FS-1 model file. Layer files it names that are found neither next to the model nor in the
    /// material library are asked for; any left unresolved open as red placeholder layers. Notes on settings
    /// converted with a different meaning (or not converted) are shown afterwards.
    /// </summary>
    private async Task OpenFsModelAsync(string path)
    {
        var folders = MaterialLibrary.SearchFolders;
        var import = FsModelImporter.Import(path, folders);
        if (import.MissingMaterials.Count > 0)
        {
            var chosen = await AskForLayerFilesAsync(import.MissingMaterials);
            if (chosen == null) return;   // cancelled
            if (chosen.Count > 0) import = FsModelImporter.Import(path, folders, chosen);
        }

        _vm.OpenModel(import.Model);

        var lines = new List<string>(import.Notes);
        if (import.MissingMaterials.Count > 0)
            lines.Add($"Still missing (red placeholder layers): {string.Join(", ", import.MissingMaterials)}.");
        if (lines.Count == 0) return;

        var list = new StackPanel { Spacing = 8 };
        foreach (var line in lines)
            list.Children.Add(new TextBlock { Text = "•  " + line, TextWrapping = TextWrapping.Wrap });
        await new ContentDialog
        {
            Title = "Film Sense model opened",
            Content = new ScrollViewer { Content = list, MaxHeight = 420 },
            CloseButtonText = "OK",
            XamlRoot = XamlRoot,
        }.ShowAsync();
    }

    /// <summary>Lists the FS-1 layer files that were not found, each with a Browse button. Returns the files the
    /// user picked (by layer-file name; possibly none), or null when the open was cancelled.</summary>
    private async Task<Dictionary<string, string>?> AskForLayerFilesAsync(IReadOnlyList<string> missing)
    {
        var chosen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "This Film Sense model uses layer files that were not found next to the model or in the material library. " +
                   "Choose a file for each, or open the model with red placeholder layers.",
            TextWrapping = TextWrapping.Wrap,
        });

        foreach (var name in missing)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var state = new TextBlock
            {
                Text = "Not found",
                FontSize = 12,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            label.Children.Add(state);
            row.Children.Add(label);

            var browse = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(browse, 1);
            browse.Click += async (_, _) =>
            {
                var file = await PickFileAsync(".txt", ".nk");
                if (file == null) return;
                chosen[name] = file;
                state.Text = System.IO.Path.GetFileName(file);
                state.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            };
            row.Children.Add(browse);
            panel.Children.Add(row);
        }

        var dialog = new ContentDialog
        {
            Title = "Missing layer files",
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            PrimaryButtonText = "Open",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? chosen : null;
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        string? path;
        var tutorials = Services.AppServices.Tutorials;
        if (tutorials.PreferLastProjectFolderForOpen
            && !string.IsNullOrEmpty(tutorials.LastSavedProjectFolder))
        {
            IntPtr hwnd = App.MainWindow is null
                ? IntPtr.Zero
                : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var picked = NativeOpenFileDialog.PickFiles(
                hwnd,
                tutorials.LastSavedProjectFolder!,
                "Open Project",
                ".proj", ".fsproj");
            path = picked.Length > 0 ? picked[0] : null;
        }
        else
        {
            path = await PickFileAsync(".proj", ".fsproj");
        }

        if (path == null) return;
        await EndRunningOperationAsync();
        try
        {
            Services.AppServices.Analysis.OpenProject(path);
            Services.LastFolder.Note(path);
            Services.AppServices.Tutorials.NotifyProjectOpened();
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Open Project failed", ex.Message);
            return;
        }

        await MaybeOfferFormatUpgradeAsync(path, ".proj", "project");
    }

    private async void SaveProject_Click(object sender, RoutedEventArgs e)
    {
        string? path = PickSaveFileNative("Save Project", "project", ("FS Studio Project", ".proj"));
        if (path == null) return;
        try
        {
            Services.AppServices.Analysis.SaveProject(path);
            Services.AppServices.Tutorials.NotifyProjectSaved(path);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Save Project failed", ex.Message);
        }
    }

    /// <summary>Set when the user picked "Don't ask again" on the format-upgrade prompt: suppresses
    /// further prompts until the app restarts (static - survives panel re-creation). The PERMANENT
    /// off-switch stays in Options -> Analysis -> "Offer to rename old file formats".</summary>
    private static bool _formatUpgradeSuppressedThisSession;

    /// <summary>
    /// FS Studio canonical extensions: data .fs, layer .nk, model .mod, project .proj. When a file was
    /// opened with an old / non-compliant extension, offer to RENAME it to the canonical one (contents
    /// unchanged; the loaders sniff content, not extension). Off switch: Options -> Analysis ->
    /// "Offer to rename old file formats"; "Don't ask again" suppresses for this session only.
    /// </summary>
    private async Task MaybeOfferFormatUpgradeAsync(string path, string canonicalExt, string kindLabel)
    {
        try
        {
            if (_formatUpgradeSuppressedThisSession) return;
            if (!Services.AnalysisSettings.Current.OfferFormatUpgrade) return;
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
            string ext = System.IO.Path.GetExtension(path);
            if (string.Equals(ext, canonicalExt, StringComparison.OrdinalIgnoreCase)) return;

            // Button order: Rename | Keep as is | Don't ask again (the close button renders last).
            // "Don't ask again" must be detected via CloseButtonClick - an Escape dismiss also
            // returns ContentDialogResult.None, and casually dismissing must NOT suppress prompts.
            var dialog = new ContentDialog
            {
                Title = "Old file format",
                Content = $"'{System.IO.Path.GetFileName(path)}' uses an old or non-compliant {kindLabel} " +
                          $"extension ('{ext}'). Rename it to the FS Studio format ('{canonicalExt}')?\n\n" +
                          "The file contents are unchanged. This prompt can be turned off permanently in Options.",
                PrimaryButtonText = "Rename",
                SecondaryButtonText = "Keep as is",
                CloseButtonText = "Don't ask again",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };

            bool dontAskClicked = false;
            dialog.CloseButtonClick += (_, _) => dontAskClicked = true;

            var result = await dialog.ShowAsync();
            if (dontAskClicked)
            {
                _formatUpgradeSuppressedThisSession = true;
                return;
            }

            if (result != ContentDialogResult.Primary) return;

            string target = System.IO.Path.ChangeExtension(path, canonicalExt);
            if (System.IO.File.Exists(target))
            {
                await ShowErrorAsync("Rename failed", $"'{System.IO.Path.GetFileName(target)}' already exists in that folder.");
                return;
            }

            System.IO.File.Move(path, target);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Rename failed", ex.Message);
        }
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private async void SaveData_Click(object sender, RoutedEventArgs e)
    {
        if (!Services.AppServices.Analysis.HasSaveableData)
        {
            await ShowErrorAsync("Save Data", "There is no loaded data to save.");
            return;
        }

        string? path = PickSaveFileNative("Save Data", "data",
            ("FS Studio Data", ".fs"), ("Data file (text)", ".txt"));
        if (path == null) return;
        try
        {
            await Services.AppServices.Analysis.SaveDataAsync(path);   // a long Real Time run's text is built off the UI thread
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Save Data failed", ex.Message);
        }
    }

    private async void SaveModel_Click(object sender, RoutedEventArgs e)
    {
        // Hidden: Shift+click saves the model for the FS-1 instrument instead.
        if (IsKeyDown(Windows.System.VirtualKey.Shift))
        {
            await SaveFsModelAsync();
            return;
        }

        string? path = PickSaveFileNative("Save Model", "model",
            ("FS Studio Model", ".mod"), ("Model (JSON)", ".json"));
        if (path == null) return;
        try
        {
            _vm.SaveModel(path);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Save Model failed", ex.Message);
        }
    }

    /// <summary>Saves the model as an FS-1 "Film_Sense_Model" file, plus the layer files it needs next to it.</summary>
    private async Task SaveFsModelAsync()
    {
        string? path = PickSaveFileNative("Save as Film Sense Model", "model", ("Film Sense model (FS-1)", ".txt"));
        if (path == null) return;
        try
        {
            var session = Services.AppServices.Analysis;
            var samples = session.Store.Samples.Select(s => s.Model).OfType<ModelObject>().ToList();
            var export = FsModelWriter.Build(session.Model, System.IO.Path.GetDirectoryName(path) ?? "",
                MaterialLibrary.InstrumentLibraryFolders, samples.Count > 1 ? samples : null);
            FsModelWriter.Save(export, path);

            var lines = new List<string>(export.Notes);
            if (export.LayerFiles.Count > 0)
                lines.Insert(0, $"Layer files saved next to the model: {string.Join(", ", export.LayerFiles.Keys)}. " +
                                "The instrument looks for them in its layers folder or next to the model.");
            if (lines.Count == 0) return;

            var list = new StackPanel { Spacing = 8 };
            foreach (var line in lines)
                list.Children.Add(new TextBlock { Text = "•  " + line, TextWrapping = TextWrapping.Wrap });
            await new ContentDialog
            {
                Title = "Film Sense model saved",
                Content = new ScrollViewer { Content = list, MaxHeight = 420 },
                CloseButtonText = "OK",
                XamlRoot = XamlRoot,
            }.ShowAsync();
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Save as Film Sense model failed", ex.Message);
        }
    }

    /// <summary>Model button: replace the current model with a prebuilt starting model (undoable).</summary>
    private async void PrebuiltModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Text: { } name }) return;
        try
        {
            _vm.LoadPrebuiltModel(name);
        }
        catch (System.Exception ex)
        {
            Services.AppLog.Error($"Prebuilt model '{name}' failed", ex);
            await ShowErrorAsync("Open model failed", ex.Message);
        }
    }

    /// <summary>Right-click on the model button: clear the whole model after confirmation.</summary>
    private async void ClearModel_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsModelEmpty) return;

        var confirm = new ContentDialog
        {
            Title = "Clear model",
            Content = "Remove all layers from the current model? The loaded data is kept.",
            PrimaryButtonText = "Clear",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() == ContentDialogResult.Primary)
        {
            _vm.ClearModel();
            Services.AppServices.Tutorials.NotifyModelCleared();
        }
    }

    /// <summary>Saves one layer's material: parameterized (dispersion model) or tabulated (n,k grid).</summary>
    private async Task SaveLayerAsync(LayerRowViewModel row)
    {
        var material = row?.Layer?.Material;
        if (material == null) return;

        var (minNm, maxNm) = Services.AppServices.Analysis.FullMeasuredWavelengthSpan();
        // An already-tabulated material (directly, or as a graded profile's inner) has no dispersion model,
        // so the dialog offers only "Tabulated" (Parameterized is grayed out).
        var core = material is GradedModel graded ? graded.Inner : material;
        bool sourceTabulated = core is TabulatedModel;
        var dlg = new Dialogs.SaveLayerDialog(minNm, maxNm, sourceIsTabulated: sourceTabulated) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        bool tabulated = dlg.IsTabulated;
        string savePath = dlg.ResultPath;
        if (string.IsNullOrWhiteSpace(savePath)) return;

        // The destination was visible (and editable) inside the dialog — no second save dialog.
        // The overwrite confirmation the system dialog used to provide happens here instead.
        if (System.IO.File.Exists(savePath))
        {
            var overwrite = new ContentDialog
            {
                Title = "Replace file?",
                Content = $"{System.IO.Path.GetFileName(savePath)} already exists in this folder.",
                PrimaryButtonText = "Replace",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };
            if (await overwrite.ShowAsync() != ContentDialogResult.Primary) return;
        }

        Services.LastFolder.Note(savePath);

        try
        {
            if (!tabulated)
            {
                Analysis.MaterialFileWriter.SaveParameterized(material, savePath);
                OnLayerFileSaved(row, material, savePath);
                return;
            }

            double[] wls;
            if (dlg.UseCustomRange)
            {
                if (!(dlg.MinNm > 0) || !(dlg.MaxNm > dlg.MinNm) || !(dlg.StepNm > 0))
                {
                    await ShowErrorAsync("Save layer", "Enter a valid wavelength range (Max > Min > 0) and a positive step.");
                    return;
                }
                double points = (dlg.MaxNm - dlg.MinNm) / dlg.StepNm + 1;
                if (points > 1_000_000)
                {
                    await ShowErrorAsync("Save layer", $"That range/step would produce {points:N0} points. Use a coarser step or a narrower range.");
                    return;
                }
                wls = Analysis.AnalysisSession.BuildGrid(dlg.MinNm, dlg.MaxNm, dlg.StepNm);
            }
            else
            {
                wls = Services.AppServices.Analysis.GetDatasetWavelengths();
                if (wls.Length == 0)
                {
                    await ShowErrorAsync("Save layer", "No dataset wavelengths are loaded. Load data or choose a custom range.");
                    return;
                }
            }

            Analysis.MaterialFileWriter.SaveTabulated(material, wls, row.Layer.Name, savePath);
            OnLayerFileSaved(row, material, savePath);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Save layer failed", ex.Message);
        }
    }

    /// <summary>Native save dialog starting in the shared last-used folder (every open/save
    /// updates it, so all file types follow the user's working directory).</summary>
    private static string? PickSaveFileNative(string title, string suggestedName, params (string Label, string Ext)[] types)
    {
        IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = Services.LastFolder.Path
            ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
        string? path = Tutorial.NativeOpenFileDialog.PickSaveFile(hwnd, start, title, suggestedName, types);
        Services.LastFolder.Note(path);
        return path;
    }

    /// <summary>After a successful layer save: the layer takes the saved file's name, and its
    /// parameterization stops fitting (a saved layer is a finished reference).</summary>
    private static void OnLayerFileSaved(LayerRowViewModel row, IMaterialModel material, string savePath)
    {
        LayerFactory.DisableFits(material);
        string stem = System.IO.Path.GetFileNameWithoutExtension(savePath);
        if (!string.IsNullOrWhiteSpace(stem))
            row.Layer.Name = stem;   // the saved file IS the identity — no "Film - "/"Substrate - " prefix
        Services.AppServices.Analysis.NotifyModelChanged();   // rebuilds the stack UI (name + F flags)
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "layer";
        foreach (var c in System.IO.Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    internal async void EditOscillators_Click(object sender, RoutedEventArgs e)
    {
        // The layer whose editor the button is in (several can be open), else the selected one.
        var row = (sender as FrameworkElement)?.DataContext is ParamGroupViewModel { Owner: { } owner } ? owner : _vm.SelectedRow;
        if (row?.Layer?.Material is not (OscillatorModel or CauchyModel))
            return;

        await OpenOscillatorEditorAsync(row, createFresh: false);
    }

    /// <summary>The ε₂ header's Fit all: marks every oscillator's parameters (the imaginary part; not ε∞ or the poles)
    /// for fitting. When every one is already fit, it turns them all off instead (a toggle).</summary>
    internal void FitAllParams_Click(object sender, RoutedEventArgs e)
    {
        var row = (sender as FrameworkElement)?.DataContext is ParamGroupViewModel { Owner: { } owner } ? owner : _vm.SelectedRow;
        if (row == null) return;
        var oscParams = row.ParameterGroups.Where(g => g.IsOscillator).SelectMany(g => g.Parameters).ToList();
        if (oscParams.Count == 0) return;
        bool fit = !oscParams.All(p => p.Fit);
        foreach (var p in oscParams) p.Fit = fit;
    }

    private async Task OpenOscillatorEditorAsync(LayerRowViewModel row, bool createFresh)
    {
        var dialog = new OscillatorEditorDialog(
            row.Layer, AppServicesWavelengths(), createFresh,
            transparentEdgeNm: Services.AppServices.Analysis.GetTransparentEdgeWl())
        {
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && dialog.ResultMaterial != null)
            _vm.ReplaceLayerMaterial(row, dialog.ResultMaterial, "Oscillator");
    }

    private static double[] AppServicesWavelengths()
        => Services.AppServices.Analysis.BuildDispersionWavelengthGrid();

    // ---- System Model (Gen4 instrument matrices) --------------------------------------------------------

    /// <summary>System chip selected: its editor replaces the layer list and property region, and the layer tools
    /// leave the toolbar. A beam-splitter chip keeps the normal layer editor (its plate is the model); AI fit is
    /// off in the mode.</summary>
    private void UpdateSystemModeUi()
    {
        bool systemChip = _sysVm.IsActive;
        // A retarder or polarizer model (not in System Model mode): its editor instead of the layer stack; the Model menu
        // stays (to go back to a layer model), the layer tools and AI fit go.
        bool element = !systemChip && Services.AppServices.Analysis.IsElementMode;
        var layerUi = systemChip || element ? Visibility.Collapsed : Visibility.Visible;
        SystemPanelHost.Visibility = systemChip ? Visibility.Visible : Visibility.Collapsed;
        ElementPanelHost.Visibility = element ? Visibility.Visible : Visibility.Collapsed;
        LayerList.Visibility = layerUi;
        LayerPropertiesScroll.Visibility = layerUi;
        ModelButton.Visibility = systemChip ? Visibility.Collapsed : Visibility.Visible;
        AddLayerButton.Visibility = layerUi;
        RemoveLayerButton.Visibility = layerUi;
        ReplaceMaterialButton.Visibility = layerUi;
        AiFitButton.Visibility = Services.AppServices.Analysis.IsSystemMode || element ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Model menu ▸ Retarder / Polarizer (Mueller matrix): a new element model for the current Mueller matrix
    /// measurement, its starting values from FS Studio's quick waveplate / polarizer fits.</summary>
    private void ElementModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string tag }) return;
        var kind = tag == "Polarizer" ? FilmSenseStudio.Model.Elements.ElementKind.Polarizer : FilmSenseStudio.Model.Elements.ElementKind.Retarder;
        try
        {
            _vm.LoadElementModel(kind);
        }
        catch (Exception ex)
        {
            Services.AppLog.Error($"New {tag} model failed", ex);
        }
    }

    private async void OpenSystemModelData_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFileAsync(".txt");
        if (path != null) await OpenSystemModelFileAsync(path);
    }

    /// <summary>Opens a Gen4 instrument-matrix file into System Model mode. The LED wavelengths come from the
    /// instrument's WvlCal.txt beside the file (or in its config folder); without one, the user picks it or takes
    /// the nominal FS-8 wavelengths.</summary>
    private async Task OpenSystemModelFileAsync(string path)
    {
        SystemModel.InstrumentMatrixData data;
        try
        {
            data = SystemModel.InstrumentMatrixParser.Parse(path);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Open System Model Data failed", ex.Message);
            return;
        }

        if (data.Wavelengths.Length != data.LedCount)
        {
            var ask = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "LED wavelengths",
                Content = new TextBlock
                {
                    Text = "No WvlCal.txt for this instrument was found beside the file or in its config folder. The model needs each LED's peak wavelength.\n\nChoose the instrument's WvlCal.txt, or use the nominal FS-8 wavelengths.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Choose WvlCal.txt...",
                SecondaryButtonText = "Use nominal",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            var choice = await ask.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            if (choice == ContentDialogResult.Primary)
            {
                var wvl = await PickFileAsync(".txt");
                if (wvl == null) return;
                if (!SystemModel.InstrumentMatrixParser.TryLoadWavelengths(data, wvl, out string error))
                {
                    await ShowErrorAsync("WvlCal.txt", error);
                    return;
                }
            }
            else
            {
                SystemModel.InstrumentMatrixParser.UseNominalWavelengths(data);
            }
        }

        await EndRunningOperationAsync();
        try
        {
            Services.AppServices.Analysis.OpenSystemModelData(data);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Open System Model Data failed", ex.Message);
        }
    }

    /// <summary>A System Model simulation: the model from FS-1's starting values with no calibration data, its LEDs
    /// from an instrument's WvlCal.txt or the nominal FS-8 set.</summary>
    private async void NewSystemSimulation_Click(object sender, RoutedEventArgs e)
    {
        var ask = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "New System Model Simulation",
            Content = new TextBlock
            {
                Text = "The simulation starts from FS-1's starting values. Its LEDs can come from an instrument's WvlCal.txt (peak wavelengths and lineshapes) or be the nominal FS-8 set.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Choose WvlCal.txt...",
            SecondaryButtonText = "Nominal FS-8",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Secondary,
        };
        var choice = await ask.ShowAsync();
        if (choice == ContentDialogResult.None) return;

        SystemModel.InstrumentMatrixData data;
        if (choice == ContentDialogResult.Primary)
        {
            var wvl = await PickFileAsync(".txt");
            if (wvl == null) return;
            if (SystemModel.InstrumentMatrixParser.ReadWvlCalPeaks(wvl) is not { Length: > 0 } peaks)
            {
                await ShowErrorAsync("WvlCal.txt", "Not a WvlCal.txt file.");
                return;
            }
            data = SystemModel.InstrumentMatrixData.CreateSimulation(peaks.Length);
            if (!SystemModel.InstrumentMatrixParser.TryLoadWavelengths(data, wvl, out string error))
            {
                await ShowErrorAsync("WvlCal.txt", error);
                return;
            }
        }
        else
        {
            data = SystemModel.InstrumentMatrixData.CreateSimulation(FilmSenseStudio.Data.FsLedDefaults.Fs8Table.Length);
            SystemModel.InstrumentMatrixParser.UseNominalWavelengths(data);
        }

        await EndRunningOperationAsync();
        try
        {
            Services.AppServices.Analysis.OpenSystemModelData(data);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("New System Model Simulation failed", ex.Message);
        }
    }

    private async void SystemValueEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is SystemValueViewModel v)
            await EditParameterAsync(v.Param, v.ApplyEdited, systemValue: true);
    }

    private void SystemFitAllJoint_Click(object sender, RoutedEventArgs e) => _sysVm.FitAllRecordsCommand.Execute("joint");

    private void SystemFitAllFs1_Click(object sender, RoutedEventArgs e) => _sysVm.FitAllRecordsCommand.Execute("fs1");

    private async void SystemExportCsv_Click(object sender, RoutedEventArgs e)
    {
        string csv = _sysVm.BuildBatchCsv();
        if (string.IsNullOrEmpty(csv)) return;
        string stem = System.IO.Path.GetFileNameWithoutExtension(Services.AppServices.Analysis.LastFileName);
        string? path = PickSaveFileNative("Export System Model results", $"{stem} system model", ("CSV", ".csv"));
        if (path == null) return;
        try
        {
            System.IO.File.WriteAllText(path, csv);
        }
        catch (System.Exception ex)
        {
            await ShowErrorAsync("Export failed", ex.Message);
        }
    }

    private async Task<string?> PickFileAsync(params string[] extensions)
    {
#if HAS_UNO
        // macOS: the native open panel, in the last folder (or Documents)
        await Task.CompletedTask;
        var macPick = Tutorial.NativeOpenFileDialog.PickFiles(IntPtr.Zero, Services.LastFolder.Path ?? Tutorial.NativeOpenFileDialog.DefaultFolder, "Open", extensions);
        string? macPath = macPick.Length > 0 ? macPick[0] : null;
        Services.LastFolder.Note(macPath);
        return macPath;
#endif
        // Once a working folder is known, the native dialog starts there (WinRT pickers cannot
        // start in an arbitrary folder); first run falls back to the Documents-library picker.
        if (Services.LastFolder.Path is { } start)
        {
            IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var picked = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Open", extensions);
            string? p = picked.Length > 0 ? picked[0] : null;
            Services.LastFolder.Note(p);
            return p;
        }

        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        InitWithWindow(picker);

        var file = await picker.PickSingleFileAsync();
        Services.LastFolder.Note(file?.Path);
        return file?.Path;
    }

    private async Task<System.Collections.Generic.List<string>> PickFilesAsync(params string[] extensions)
    {
#if HAS_UNO
        await Task.CompletedTask;
        var macPicked = Tutorial.NativeOpenFileDialog.PickFiles(IntPtr.Zero, Services.LastFolder.Path ?? Tutorial.NativeOpenFileDialog.DefaultFolder, "Open", extensions);
        if (macPicked.Length > 0) Services.LastFolder.Note(macPicked[0]);
        return macPicked.ToList();
#endif
        if (Services.LastFolder.Path is { } start)
        {
            IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var picked = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Open", extensions);
            if (picked.Length > 0) Services.LastFolder.Note(picked[0]);
            return picked.ToList();
        }

        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        InitWithWindow(picker);

        var files = await picker.PickMultipleFilesAsync();
        var list = files.Select(f => f.Path).ToList();
        if (list.Count > 0) Services.LastFolder.Note(list[0]);
        return list;
    }

    private static void InitWithWindow(object picker)
    {
        if (App.MainWindow is null) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }
}
