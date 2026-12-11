using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Model;
using FilmSenseStudio.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace FilmSenseStudio.Views.Dialogs;

public sealed partial class OscillatorEditorDialog : ContentDialog
{
    private enum DragKind { None, Peak, Width, BandGap, DrudeShape }

    private const double KnobSize = 14;
    private const double DefaultBroadeningEv = OscillatorEditorViewModel.DefaultBroadeningEv;
    private static readonly Color AccentColor = Color.FromArgb(255, 255, 90, 82);
    private static readonly Color BandGapColor = Color.FromArgb(255, 120, 210, 140);
    private static readonly Color DrudeShapeColor = Color.FromArgb(255, 235, 180, 90);

    private readonly OscillatorEditorViewModel _vm;
    private bool _syncingPlotZoom;
    private bool _xamlRootSizeHooked;

    // Preferred size on a large display. ApplyResponsiveSize() shrinks the dialog below these to fit the
    // available window (Remote Desktop / Parallels are often smaller or DPI-scaled). The column MinWidths
    // (300 + splitter + 360) keep it usable down to ~700 px wide.
    private const double PreferredWidth = 1572;
    private const double PreferredHeight = 640;

    // The left side (the values and the oscillator list): by default wide enough for four values on a line. A width the
    // user dragged the divider to is kept while the program runs, so the editor reopens the way it was left.
    private const double PreferredLeftWidth = 600;
    private const double SplitterWidth = 12, PlotsMinWidth = 360, LeftMinWidth = 300;
    private static double _leftWidth = double.NaN;   // the user's own width; NaN = none yet (the default)
    private double _leftWidthSet = double.NaN;       // the width this dialog last set, to tell a drag from its own sizing

    private DragKind _dragKind = DragKind.None;
    private FrameworkElement? _activeKnob;

    private Line? _widthLine;
    private Ellipse? _peakKnob;
    private Ellipse? _leftKnob;
    private Ellipse? _rightKnob;
    private Line? _bandGapLine;
    private Rectangle? _bandGapKnob;
    private Rectangle? _drudeShapeKnob;

    // "Expand the x-axis": kept while the program runs, so the editor reopens the way it was left.
    private static bool _expandAxis;

    // What the plots show, kept from run to run: eps-1 / eps-2 (the default) or n / k, against photon energy (the
    // default: an oscillator's shape is symmetric in eV) or wavelength.
    private const string EnergyAxisKey = "OscEditor.EnergyAxis", ShowNkKey = "OscEditor.ShowNk";
    private static bool _energyAxis = StoredChoice(EnergyAxisKey, true);
    private static bool _showNk = StoredChoice(ShowNkKey, false);
    private bool _settingAxis;   // both plots are being switched from here: their range events are not acted on

    // Handles farther out than these are not brought into view (24.8 eV and 0.1 eV).
    private const double ExpandFloorNm = 50, ExpandCeilingNm = 12400;

    // The x-limits (nm) the model curves were last drawn over: the data's, or wider while the x-axis is expanded.
    private double _plotMinNm = double.NaN, _plotMaxNm = double.NaN;

    // Absorbing-region edge (nm) to zoom to on open (the fit window then tracks the visible range). NaN = none.
    private readonly double _initialFitMaxNm;
    private double _lastAutoOscResolutionEv = DefaultBroadeningEv;

    public IMaterialModel? ResultMaterial { get; private set; }

    public OscillatorEditorDialog(LayerModel layer, double[] wavelengths, bool createFresh = false,
        double transparentEdgeNm = double.NaN, double[]? measuredWavelengths = null)
    {
        InitializeComponent();


        _vm = new OscillatorEditorViewModel(layer.Material, wavelengths, createFresh, measuredWavelengths);
        Services.OscillatorAiService.Preload();
        DataContext = _vm;
        ExpandAxisCheck.IsChecked = _expandAxis;
        QuantityBox.SelectedIndex = _showNk ? 1 : 0;
        AxisUnitBox.SelectedIndex = _energyAxis ? 0 : 1;
        // The eV axis converts as the oscillator model does (E = 1240/λ), so a peak at 3 eV reads 3 eV on it.
        PlotEps1.EnergyAxisHcEvNm = PlotEps2.EnergyAxisHcEvNm = 1240.0;
        PlotEps1.ShowEnergyScale = PlotEps2.ShowEnergyScale = _energyAxis;

        // The fit honors the VISIBLE (zoomed) wavelengths: drag-zoom on eps-2 to restrict the fit window,
        // double-click to fit the full range. On open, zoom to the absorbing region (shortest wl up to the
        // Cauchy transparent edge) when one is known, so the fit + Auto-Osc default there.
        _initialFitMaxNm = double.IsFinite(transparentEdgeNm) && transparentEdgeNm > 0 ? transparentEdgeNm : double.NaN;

        _vm.Changed += OnVmChanged;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OscillatorEditorViewModel.SelectedOscillator))
            {
                RefreshPlots();   // the selected oscillator's own curve is one of the eps-2 plot's lines
                PositionHandles();
            }
        };
        PrimaryButtonClick += (_, _) => ResultMaterial = _vm.Working;
        Closing += (_, _) => RememberLeftWidth();

        // Keep eps-1/eps-2 zoom linked, and make the fit window track the visible (zoomed) range.
        PlotEps1.VisibleRangeChanged += (_, _) => OnPlotRangeChanged(from: PlotEps1, to: PlotEps2);
        PlotEps2.VisibleRangeChanged += (_, _) => OnPlotRangeChanged(from: PlotEps2, to: PlotEps1);
        PlotEps2.PlotPointerPressed += PlotEps2_PlotPointerPressed; // Shift+click still drops an oscillator

        Loaded += (_, _) =>
        {
            ApplyResponsiveSize();
            if (XamlRoot is not null && !_xamlRootSizeHooked)
            {
                _xamlRootSizeHooked = true;
                XamlRoot.Changed += (_, _) => ApplyResponsiveSize();   // window resize / DPI change while open
            }
            RefreshPlots();
            double dataMin = _vm.Wavelengths.Count > 0 ? _vm.Wavelengths.Min() : double.NaN;
            // With the x-axis expanded the view starts at the plotted limit, so handles below the data show; the fit
            // window is the visible part of the data either way.
            // The oscillator networks read the whole curve (the transparent part sets the background), so with them
            // the editor opens on the full range; without them it opens on the absorbing region as before.
            double viewMin = double.IsFinite(_plotMinNm) ? Math.Min(_plotMinNm, dataMin) : dataMin;
            if (!OscillatorEditorViewModel.AiAutoOscAvailable &&
                double.IsFinite(_initialFitMaxNm) && double.IsFinite(dataMin) && _initialFitMaxNm > dataMin)
                PlotEps2.SetVisibleXRange(viewMin, _initialFitMaxNm); // zoom to absorbing region -> drives the fit window
            else
            {
                PlotEps1.ZoomExtents();
                PlotEps2.ZoomExtents();
            }
            PositionHandles();
            // once more when the plot has drawn at its opening range: placed before that, the knobs sat about 12 nm
            // to the left of the curve until the first click
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, PositionHandles);
        };
    }

    /// <summary>
    /// Clamps the dialog to the available <see cref="ContentDialog.XamlRoot"/> size so it never overflows a
    /// smaller or DPI-scaled window (Remote Desktop, Parallels). On a large display it stays at the preferred
    /// 1572x640; on a small one it shrinks, and the inner ScrollViewer / star columns absorb the difference.
    /// </summary>
    private void ApplyResponsiveSize()
    {
        var root = XamlRoot;
        if (root is null) return;

        double availW = root.Size.Width;
        double availH = root.Size.Height;
        if (availW <= 0 || availH <= 0) return;

        // Leave a margin for the dialog chrome (rounded frame padding, title bar, and the command buttons
        // along the bottom) plus a little breathing room from the window edges.
        double width = System.Math.Min(PreferredWidth, availW - 64);
        double height = System.Math.Min(PreferredHeight, availH - 160);

        // Never go below the content's own minimum (column MinWidths + splitter); otherwise let it shrink.
        RootGrid.Width = System.Math.Max(700, width);
        RootGrid.Height = System.Math.Max(360, height);
        ApplyLeftWidth();
    }

    /// <summary>Notes a width the user dragged the left side to: the divider sets the column's width, which then differs
    /// from the one last set here.</summary>
    private void RememberLeftWidth()
    {
        if (!LeftColumn.Width.IsAbsolute || !double.IsFinite(_leftWidthSet)) return;
        double now = LeftColumn.Width.Value;
        if (Math.Abs(now - _leftWidthSet) > 1) _leftWidth = now;
    }

    /// <summary>The left side's width: the user's own, else the default, and never so wide that the plots lose their
    /// minimum (a small window).</summary>
    private void ApplyLeftWidth()
    {
        RememberLeftWidth();
        double room = RootGrid.Width - SplitterWidth - PlotsMinWidth;
        double wanted = double.IsFinite(_leftWidth) ? _leftWidth : PreferredLeftWidth;
        double left = Math.Max(LeftMinWidth, Math.Min(wanted, room));
        LeftColumn.Width = new GridLength(left);
        _leftWidthSet = left;
    }

    /// <summary>The fit honors the currently-visible (zoomed) wavelengths: push the eps-2 plot's visible X
    /// range into the VM as the fit window, or clear it (fit everything) when zoomed to full extents.</summary>
    private void UpdateFitWindowFromZoom()
    {
        var (lo, hi) = PlotEps2.VisibleXRange;
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || hi <= lo) { _vm.ClearFitRange(); return; }

        double dataMin = _vm.Wavelengths.Count > 0 ? _vm.Wavelengths.Min() : double.NaN;
        double dataMax = _vm.Wavelengths.Count > 0 ? _vm.Wavelengths.Max() : double.NaN;
        if (double.IsFinite(dataMin) && double.IsFinite(dataMax))
        {
            // An edge on the first or last wavelength is that wavelength: on the eV axis it comes back through 1240/x
            // and can be off in the last digit, which would leave that point out of the fit.
            double slack = 1e-9 * (dataMax - dataMin);
            if (lo <= dataMin + slack) lo = dataMin;
            if (hi >= dataMax - slack) hi = dataMax;
        }

        if (double.IsFinite(dataMin) && double.IsFinite(dataMax) && lo <= dataMin && hi >= dataMax)
            _vm.ClearFitRange();   // at (or beyond) full extents => no window
        else
            _vm.SetFitRange(lo, hi);
    }

    // ---- what the plots show: eps or n / k, against eV or nm ----

    private static bool StoredChoice(string key, bool fallback)
    {
        try
        {
            return Services.SettingsStore.Values.TryGetValue(key, out object? stored) && stored is bool on ? on : fallback;
        }
        catch
        {
            return fallback;   // no storage: the default
        }
    }

    private static void StoreChoice(string key, bool on)
    {
        try
        {
            Services.SettingsStore.Values[key] = on;
        }
        catch
        {
            // no storage: the choice lasts while the program runs
        }
    }

    private void QuantityBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QuantityBox is null || QuantityBox.SelectedIndex < 0) return;
        bool nk = QuantityBox.SelectedIndex == 1;
        if (nk == _showNk) return;

        _showNk = nk;
        StoreChoice(ShowNkKey, nk);
        // a y-scale typed in for the other quantity does not carry over
        foreach (var plot in new[] { PlotEps1, PlotEps2 })
            plot.PrimaryYAxisMinOverride = plot.PrimaryYAxisMaxOverride = double.NaN;
        RefreshPlots();
        PositionHandles();
    }

    private void AxisUnitBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AxisUnitBox is null || AxisUnitBox.SelectedIndex < 0) return;
        bool energy = AxisUnitBox.SelectedIndex == 0;
        if (energy != _energyAxis) SetEnergyAxis(energy);
    }

    /// <summary>
    /// Both plots against photon energy, or both against wavelength. The switch resets a plot's zoom, so a zoomed
    /// range (and with it the fit window) is put back. <paramref name="keepRangeOf"/>: the plot that still shows
    /// the range, when the other one was switched in its own right-click menu.
    /// </summary>
    private void SetEnergyAxis(bool energy, ScatterPlot? keepRangeOf = null)
    {
        var (lo, hi) = (keepRangeOf ?? PlotEps2).VisibleXRange;   // nm on either axis
        double slack = 1e-6 * (_plotMaxNm - _plotMinNm);
        bool zoomed = double.IsFinite(lo) && double.IsFinite(hi) && hi > lo && double.IsFinite(slack)
            && (lo > _plotMinNm + slack || hi < _plotMaxNm - slack);

        _energyAxis = energy;
        StoreChoice(EnergyAxisKey, energy);
        AxisUnitBox.SelectedIndex = energy ? 0 : 1;

        _settingAxis = true;
        try
        {
            PlotEps1.ShowEnergyScale = energy;
            PlotEps2.ShowEnergyScale = energy;
            if (zoomed)
            {
                PlotEps1.SetVisibleXRange(lo, hi);
                PlotEps2.SetVisibleXRange(lo, hi);
            }
        }
        finally
        {
            _settingAxis = false;
        }

        RefreshPlots();   // the expanded x-axis' margin is 5 % of the axis as it is shown
        UpdateFitWindowFromZoom();
        PositionHandles();
    }

    /// <summary>A plot's visible range changed: the other plot follows, and the fit window tracks it. The eV axis
    /// switched in a plot's own right-click menu arrives here too, and is taken as the choice for both plots.</summary>
    private void OnPlotRangeChanged(ScatterPlot from, ScatterPlot to)
    {
        if (_settingAxis) return;
        if (from.ShowEnergyScale != _energyAxis)
        {
            SetEnergyAxis(from.ShowEnergyScale, keepRangeOf: to);
            return;
        }

        SyncPlotZoom(from, to);
        UpdateFitWindowFromZoom();
    }

    private void AddTaucLorentz_Click(object sender, RoutedEventArgs e)
    {
        var en = CurrentCenterEnergy();
        _vm.AddTaucLorentz(en, DefaultBroadeningEv);
    }

    private void AddGaussian_Click(object sender, RoutedEventArgs e)
    {
        var en = CurrentCenterEnergy();
        _vm.AddGaussian(en, DefaultBroadeningEv);
    }

    private void AddLorentz_Click(object sender, RoutedEventArgs e)
    {
        var en = CurrentCenterEnergy();
        _vm.AddLorentz(en, DefaultBroadeningEv);
    }

    private void AddDrude_Click(object sender, RoutedEventArgs e)
        => _vm.AddDrude();

    private void FitToReference_Click(object sender, RoutedEventArgs e) => _vm.FitToReference();

    private void Reset_Click(object sender, RoutedEventArgs e) => _vm.Reset();

    private void FitAll_Click(object sender, RoutedEventArgs e) => _vm.SetOscillatorFitFlags(true);

    private void UnfitAll_Click(object sender, RoutedEventArgs e) => _vm.SetOscillatorFitFlags(false);

    private void RemoveAll_Click(object sender, RoutedEventArgs e) => _vm.RemoveAllOscillators();

    private void OscillatorType_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag, DataContext: OscEditorRow row }
            && Enum.TryParse<FilmSenseStudio.Model.Oscillators.OscillatorType>(tag, out var type))
            _vm.ChangeOscillatorType(row, type);
    }

    private void OscillatorDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is OscEditorRow row) _vm.RemoveOscillator(row);
    }

    private void ExpandAxis_Click(object sender, RoutedEventArgs e)
    {
        _expandAxis = ExpandAxisCheck.IsChecked == true;
        RefreshPlots();
        PositionHandles();
    }

    // ---- the values as text, as the model window lists them ----

    /// <summary>The parameter a cell shows: its Tag (an ItemsRepeater does not set a cell's DataContext to the item).</summary>
    private static ParamRowViewModel? CellRow(object sender) => (sender as FrameworkElement)?.Tag as ParamRowViewModel;

    /// <summary>A cell's tooltip: the value in full, and what the mouse does with it.</summary>
    public static string CellTip(string name, double value) =>
        $"{name} = {value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}\n" +
        "Click: type a value.  Right-click: fit on / off.  Shift+wheel: nudge.";

    private void ParamCell_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement cell || CellRow(cell) is not { } row) return;
        e.Handled = true;   // the list then does not select the oscillator, so it is selected here
        foreach (var osc in _vm.Oscillators)
            if (osc.Params.Contains(row)) { _vm.SelectedOscillator = osc; break; }
        ShowValueBox(cell, row);
    }

    private void ParamCell_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        if (CellRow(sender) is { } row) row.Fit = !row.Fit;
    }

    // A value is a plain tapped area: it lights up under the pointer, as a button would.
    private void ParamCell_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border b) b.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
    }

    private void ParamCell_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border b) b.Background = new SolidColorBrush(Colors.Transparent);
    }

    private PointerEventHandler? _cellWheelHandler;

    private void ParamCell_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement cell) return;
        _cellWheelHandler ??= ParamCell_PointerWheelChanged;
        cell.RemoveHandler(PointerWheelChangedEvent, _cellWheelHandler);
        cell.AddHandler(PointerWheelChangedEvent, _cellWheelHandler, handledEventsToo: true);
    }

    /// <summary>Shift+wheel over a value nudges it (Ctrl+Shift finer, Alt+Shift coarser), in the model window's steps;
    /// without Shift the wheel scrolls the list.</summary>
    private void ParamCell_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement cell || CellRow(cell) is not { } row) return;
        var mods = e.KeyModifiers;
        if ((mods & VirtualKeyModifiers.Shift) == 0) return;
        int delta = e.GetCurrentPoint(cell).Properties.MouseWheelDelta;
        if (delta == 0) return;
        double steps = (mods & VirtualKeyModifiers.Control) != 0 ? 1.0 : (mods & VirtualKeyModifiers.Menu) != 0 ? 100.0 : 10.0;
        row.Value += Math.Sign(delta) * steps * row.SmallStep * row.Param.Adjustment;
        e.Handled = true;
    }

    private Flyout? _valueFlyout;
    private TextBox? _valueBox;
    private CheckBox? _valueFit;
    private ParamRowViewModel? _valueRow;
    private bool _valueCancelled;

    /// <summary>
    /// The box a value is typed in, opened at its cell (this dialog cannot open the model window's parameter dialog:
    /// one dialog at a time). Enter or clicking away takes the typed value, Esc leaves the old one.
    /// </summary>
    private void ShowValueBox(FrameworkElement cell, ParamRowViewModel row)
    {
        if (_valueFlyout is null)
        {
            _valueBox = new TextBox { Width = 170 };
            _valueBox.KeyDown += ValueBox_KeyDown;
            _valueFit = new CheckBox { Content = "Fit", MinWidth = 0, VerticalAlignment = VerticalAlignment.Bottom };
            _valueFit.Click += (_, _) => { if (_valueRow is { } shown) shown.Fit = _valueFit.IsChecked == true; };
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            panel.Children.Add(_valueBox);
            panel.Children.Add(_valueFit);
            _valueFlyout = new Flyout { Content = panel, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
            _valueFlyout.Opened += (_, _) => { _valueBox.Focus(FocusState.Programmatic); _valueBox.SelectAll(); };
            _valueFlyout.Closed += (_, _) => { if (!_valueCancelled) TakeTypedValue(); _valueRow = null; };
        }
        _valueRow = row;
        _valueCancelled = false;
        _valueBox!.Header = row.Name;
        _valueBox.Text = row.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        _valueFit!.IsChecked = row.Fit;
        _valueFlyout.ShowAt(cell);
    }

    private void ValueBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        _valueCancelled = e.Key == VirtualKey.Escape;
        e.Handled = true;
        _valueFlyout?.Hide();
    }

    private void TakeTypedValue()
    {
        if (_valueRow is not { } row || _valueBox is null) return;
        string text = _valueBox.Text.Trim();
        var number = System.Globalization.NumberStyles.Float;
        if ((double.TryParse(text, number, System.Globalization.CultureInfo.InvariantCulture, out double value)
                || double.TryParse(text, number, System.Globalization.CultureInfo.CurrentCulture, out value))
            && double.IsFinite(value))
            row.Value = value;
    }

    private void PlotEps2Host_SizeChanged(object sender, SizeChangedEventArgs e) => PositionHandles();

    private void PlotEps2_PlotPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragKind != DragKind.None) return;
        if (!e.GetCurrentPoint(PlotEps2).Properties.IsLeftButtonPressed) return;
        if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift)) return;
        if (!_vm.CanShiftClickDrop) return;

        var pos = e.GetCurrentPoint(PlotEps2).Position;
        if (IsNearAnyKnob(pos)) return;

        if (!PlotEps2.TryGetDataAtControlPoint(pos, out double wavelengthNm, out _)) return;

        _vm.DropOscillatorAtReference(wavelengthNm, DefaultBroadeningEv);
        e.Handled = true;
    }
    private double? CurrentCenterEnergy()
    {
        var (min, max) = PlotEps2.VisibleXRange;
        double lo, hi;
        if (double.IsNaN(min) || double.IsNaN(max) || max <= min)
        {
            if (_vm.Wavelengths.Count == 0) return null;
            lo = _vm.Wavelengths[0];
            hi = _vm.Wavelengths[^1];
        }
        else
        {
            lo = min;
            hi = max;
        }

        if (lo <= 0 || hi <= 0) return null;
        // the middle of the range as it is plotted: in photon energy on the eV axis
        return _energyAxis ? 0.5 * (1240.0 / lo + 1240.0 / hi) : 1240.0 / (0.5 * (lo + hi));
    }

    private bool IsNearAnyKnob(Point pos)
    {
        const double hit = KnobSize * 0.75;
        bool Near(FrameworkElement? knob)
        {
            if (knob == null) return false;
            double cx = Canvas.GetLeft(knob) + KnobSize / 2;
            double cy = Canvas.GetTop(knob) + KnobSize / 2;
            return System.Math.Abs(pos.X - cx) <= hit && System.Math.Abs(pos.Y - cy) <= hit;
        }

        return Near(_peakKnob) || Near(_leftKnob) || Near(_rightKnob) || Near(_bandGapKnob) || Near(_drudeShapeKnob);
    }

    private void OnVmChanged()
    {
        RefreshPlots();
        if (_dragKind == DragKind.None)
            PositionHandles();
        else
            RepositionHandlesLive();
    }

    private void RefreshPlots()
    {
        var wl = new double[_vm.Wavelengths.Count];
        for (int i = 0; i < wl.Length; i++) wl[i] = _vm.Wavelengths[i];
        double dataMin = wl.Length > 0 ? wl.Min() : double.NaN, dataMax = wl.Length > 0 ? wl.Max() : double.NaN;

        // The plotted limits stand still while a knob is dragged (an axis that grew under the pointer would run
        // away); releasing the knob redraws with the new ones.
        var (oldMin, oldMax) = (_plotMinNm, _plotMaxNm);
        if (_dragKind == DragKind.None || !double.IsFinite(_plotMinNm))
            (_plotMinNm, _plotMaxNm) = PlottedLimits(dataMin, dataMax);
        bool below = _plotMinNm < dataMin, above = _plotMaxNm > dataMax;

        // The model is drawn over the plotted limits; the reference exists only on the data wavelengths.
        // e1 and e2 hold eps-1 and eps-2, or n and k in that view (the upper and the lower plot).
        double[] modelWl = wl;
        double[] e1, e2;
        if (below || above)
        {
            modelWl = ExpandedGrid(wl, dataMin, dataMax, _plotMinNm, _plotMaxNm);
            (e1, e2) = _vm.ComputeWorkingEpsOn(modelWl);
            if (_showNk) ToNk(e1, e2);
            HideRunawayEps1(modelWl, e1, e2, dataMin, dataMax);
        }
        else
        {
            (e1, e2) = _vm.ComputeEps(_vm.Working);
            if (_showNk) ToNk(e1, e2);
        }

        string upper = _showNk ? "n" : "eps-1", lower = _showNk ? "k" : "eps-2";
        var eps1Series = new List<PlotSeries>
        {
            new() { X = modelWl, Y = e1, Name = upper + " (model)", Color = Colors.DeepSkyBlue, Thickness = 2.2 },
        };
        var eps2Series = new List<PlotSeries>
        {
            new() { X = modelWl, Y = e2, Name = lower + " (model)", Color = Colors.DeepSkyBlue, Thickness = 2.2 },
        };

        // The selected oscillator's own shape: its eps-2 alone, under the knobs that move it (one oscillator has no
        // k of its own, so the n / k view leaves both out).
        if (!_showNk && _vm.SelectedOscillator?.Osc is { } selected)
        {
            var own = new double[modelWl.Length];
            for (int i = 0; i < own.Length; i++)
            {
                double v = modelWl[i] > 0 ? selected.EvaluateEpsilon(1240.0 / modelWl[i]).de2 : double.NaN;
                own[i] = double.IsFinite(v) ? v : double.NaN;
            }
            eps2Series.Add(new PlotSeries { X = modelWl, Y = own, Name = "selected oscillator", Color = AccentColor, Thickness = 1.6 });
        }

        if (_vm.HasReference)
        {
            var (r1, r2) = _vm.ReferenceEps();
            if (_showNk) ToNk(r1, r2);
            eps1Series.Add(new PlotSeries { X = wl, Y = r1, Name = "reference", Color = Colors.Orange, Thickness = 2.0, IsDashed = true });
            eps2Series.Add(new PlotSeries { X = wl, Y = r2, Name = "reference", Color = Colors.Orange, Thickness = 2.0, IsDashed = true });
        }

        foreach (var plot in new[] { PlotEps1, PlotEps2 })
        {
            plot.XReferenceLines.Clear();
            if (below) plot.XReferenceLines.Add((dataMin, "data limit", null));
            if (above) plot.XReferenceLines.Add((dataMax, "data limit", null));
        }

        // The plots take wavelengths (nm) either way: on the eV axis they convert them themselves.
        PlotEps1.SetSeriesAndRedraw(eps1Series, "Wavelength [nm]", upper);
        PlotEps2.SetSeriesAndRedraw(eps2Series, "Wavelength [nm]", lower);
        FollowPlottedLimits(oldMin, oldMax);
        SyncPlotZoom(from: PlotEps1, to: PlotEps2);
    }

    /// <summary>eps-1 and eps-2 to n and k, in place: N = √ε, with k taking the sign of eps-2.</summary>
    private static void ToNk(double[] e1, double[] e2)
    {
        for (int i = 0; i < e1.Length; i++)
        {
            double size = Math.Sqrt(e1[i] * e1[i] + e2[i] * e2[i]);
            double n = Math.Sqrt(Math.Max(0, 0.5 * (size + e1[i])));
            double k = Math.Sqrt(Math.Max(0, 0.5 * (size - e1[i])));
            (e1[i], e2[i]) = (n, e2[i] < 0 ? -k : k);
        }
    }

    /// <summary>The x-limits (nm) the model curves are drawn over: the data's, widened to every oscillator's handles
    /// plus 5 % of the span while "Expand the x-axis" is on.</summary>
    private (double Min, double Max) PlottedLimits(double dataMin, double dataMax)
    {
        if (!_expandAxis || !double.IsFinite(dataMin) || !double.IsFinite(dataMax)
            || !_vm.TryGetOscillatorHandleSpan(ExpandFloorNm, ExpandCeilingNm, out double handleMin, out double handleMax))
            return (dataMin, dataMax);

        double lo = Math.Min(dataMin, handleMin), hi = Math.Max(dataMax, handleMax);
        if (_energyAxis && lo > 0)
        {
            // On the eV axis the 5 % is of the span in photon energy: 5 % of the wavelengths, added below a handle in
            // the UV, would run that side out to several times the handle's energy.
            double eLo = 1240.0 / hi, eHi = 1240.0 / lo;
            double room = 0.05 * (eHi - eLo);
            return (handleMin < dataMin ? Math.Max(ExpandFloorNm, 1240.0 / (eHi + room)) : lo,
                    handleMax > dataMax ? (eLo > room ? Math.Min(ExpandCeilingNm, 1240.0 / (eLo - room)) : ExpandCeilingNm) : hi);
        }

        double margin = 0.05 * (hi - lo);
        return (handleMin < dataMin ? Math.Max(ExpandFloorNm, lo - margin) : lo,
                handleMax > dataMax ? Math.Min(ExpandCeilingNm, hi + margin) : hi);
    }

    /// <summary>The data wavelengths plus, on each widened side, points evenly spaced in photon energy (an oscillator
    /// is smooth in energy; at most 0.005 eV apart) out to the plotted limit. Ascending.</summary>
    private static double[] ExpandedGrid(double[] dataWl, double dataMin, double dataMax, double minNm, double maxNm)
    {
        var grid = new List<double>(dataWl);
        void Extend(double fromNm, double toNm)
        {
            double e0 = 1240.0 / fromNm, e1 = 1240.0 / toNm;
            int steps = (int)Math.Clamp(Math.Ceiling(Math.Abs(e1 - e0) / 0.005), 50, 4000);
            for (int i = 1; i <= steps; i++) grid.Add(1240.0 / (e0 + (e1 - e0) * i / steps));
        }

        if (minNm < dataMin) Extend(dataMin, minNm);
        if (maxNm > dataMax) Extend(dataMax, maxNm);
        grid.Sort();
        return grid.ToArray();
    }

    /// <summary>
    /// Beyond the data eps-1 runs off to infinity at a background pole (UVEn, or the far infrared). Those points are
    /// left out of the curve so they don't flatten everything else. Kept is what stays within the eps-1 range over
    /// the data, widened by 1 + twice the largest eps-2 (an oscillator swings eps-1 by less than its eps-2 peak).
    /// In the n / k view the same rule is applied to n, with k in the place of eps-2.
    /// </summary>
    private static void HideRunawayEps1(double[] wl, double[] e1, double[] e2, double dataMin, double dataMax)
    {
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity, e2Max = 0;
        for (int i = 0; i < wl.Length; i++)
        {
            if (double.IsFinite(e2[i]) && e2[i] > e2Max) e2Max = e2[i];
            if (wl[i] < dataMin || wl[i] > dataMax || !double.IsFinite(e1[i])) continue;
            lo = Math.Min(lo, e1[i]);
            hi = Math.Max(hi, e1[i]);
        }

        if (hi < lo) return;
        double room = 1 + 2 * e2Max;
        for (int i = 0; i < wl.Length; i++)
        {
            if ((wl[i] < dataMin || wl[i] > dataMax) && (e1[i] < lo - room || e1[i] > hi + room)) e1[i] = double.NaN;
        }
    }

    /// <summary>
    /// After the plotted limits changed (the option, or an oscillator beyond the data moved): a view edge that
    /// reached the old limit goes to the new one, and no edge is left outside the curves. The visible part of the
    /// data, and with it the fit window, stays what it was.
    /// </summary>
    private void FollowPlottedLimits(double oldMin, double oldMax)
    {
        if (!double.IsFinite(oldMin) || !double.IsFinite(oldMax) || !double.IsFinite(_plotMinNm) || !double.IsFinite(_plotMaxNm)) return;
        if (oldMin == _plotMinNm && oldMax == _plotMaxNm) return;

        var (lo, hi) = PlotEps1.VisibleXRange;
        if (!double.IsFinite(lo) || !double.IsFinite(hi)) return;

        double slack = 1e-6 * (oldMax - oldMin);
        bool toMin = lo <= oldMin + slack || lo < _plotMinNm, toMax = hi >= oldMax - slack || hi > _plotMaxNm;
        if (toMin) lo = _plotMinNm;
        if (toMax) hi = _plotMaxNm;
        if ((toMin && toMax) || hi <= lo) PlotEps1.ZoomExtents();
        else PlotEps1.SetVisibleXRange(lo, hi);
    }

    /// <summary>Keeps eps-1 and eps-2 x-axis zoom linked (drag-zoom, double-click extents).</summary>
    private void SyncPlotZoom(ScatterPlot from, ScatterPlot to)
    {
        if (_syncingPlotZoom) return;

        _syncingPlotZoom = true;
        try
        {
            // the zoom as it is drawn (not through wavelengths: an eV axis can start at 0 eV, which none reaches)
            to.MatchXZoom(from);

            if (ReferenceEquals(to, PlotEps2) && _dragKind == DragKind.None)
                PositionHandles();
        }
        finally
        {
            _syncingPlotZoom = false;
        }
    }

    // ---- Draggable handles on the eps-2 plot ----------------------------

    private bool ComputeHandlePoints(out Point peak, out Point left, out Point right, out bool hasWidth)
    {
        peak = left = right = default;
        hasWidth = false;

        if (!_vm.TryGetFwhmHandleData(out double peakWl, out double peakEps2,
                out double leftWl, out double leftEps2, out double rightWl, out double rightEps2))
            return false;

        if (!PlotEps2.TryGetControlPointForData(peakWl, peakEps2, out peak))
            return false;

        bool okL = leftWl > 0 && leftEps2 >= 0
            && PlotEps2.TryGetControlPointForData(leftWl, leftEps2, out left);
        bool okR = rightWl > 0 && rightEps2 >= 0
            && PlotEps2.TryGetControlPointForData(rightWl, rightEps2, out right);
        hasWidth = okL && okR;
        return true;
    }

    private void ClearOverlayElements()
    {
        HandleOverlay.Children.Clear();
    }

    private void PositionHandles()
    {
        ClearOverlayElements();
        _widthLine = null;
        _peakKnob = null;
        _leftKnob = null;
        _rightKnob = null;
        _bandGapLine = null;
        _bandGapKnob = null;
        _drudeShapeKnob = null;

        // Handles outside the plot's frame stay hidden, sideways and up or down (they would land on the axis labels,
        // the other plot or the parameter list); "Expand X-Axis" brings the ones off the wavelengths into view. A knob
        // on the frame's edge still shows whole (PlaceKnob hides one whose centre is outside).
        HandleOverlay.Clip = PlotEps2.TryGetPlotBoundsInControl(out Rect frame)
            ? new RectangleGeometry { Rect = new Rect(frame.Left - KnobSize / 2 - 1, frame.Top - KnobSize / 2 - 1, frame.Width + KnobSize + 2, frame.Height + KnobSize + 2) }
            : null;

        // The bandgap line/knob first, then the FWHM/peak/shape knobs.
        PositionBandGap();

        // The peak, width and Drude knobs sit on the oscillator's own eps-2 curve, which the n / k view does not draw.
        if (_showNk) return;

        if (!ComputeHandlePoints(out Point peak, out Point left, out Point right, out bool hasWidth))
            return;

        if (hasWidth)
        {
            _widthLine = new Line
            {
                Stroke = new SolidColorBrush(AccentColor),
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 3, 3 },
                IsHitTestVisible = false,
            };
            HandleOverlay.Children.Add(_widthLine);

            _leftKnob = MakeKnob(left, DragKind.Width, filled: false);
            _rightKnob = MakeKnob(right, DragKind.Width, filled: false);
            HandleOverlay.Children.Add(_leftKnob);
            HandleOverlay.Children.Add(_rightKnob);
            PlaceWidthLine(left, right);
        }

        _peakKnob = MakeKnob(peak, DragKind.Peak, filled: true);
        HandleOverlay.Children.Add(_peakKnob);

        // A Drude gets a SECOND dedicated knob (broadening -> Br) placed at a higher-energy /
        // shorter-wavelength point on the eps-2 curve than the amplitude (peak) knob, so the two are
        // visually distinct: amplitude knob = longest wl, shape knob = shortest wl.
        if (_vm.SelectedOscillator?.Osc is FilmSenseStudio.Model.Oscillators.DrudeOscillator
            && _vm.TryGetDrudeShapeHandleData(out double shapeWl, out double shapeEps2)
            && PlotEps2.TryGetControlPointForData(shapeWl, shapeEps2, out Point shapePt))
        {
            _drudeShapeKnob = MakeBoxKnob(shapePt, DragKind.DrudeShape);
            _drudeShapeKnob.Fill = new SolidColorBrush(DrudeShapeColor);
            ToolTipService.SetToolTip(_drudeShapeKnob, "Drude broadening Br (eV) — drag to set");
            HandleOverlay.Children.Add(_drudeShapeKnob);
        }
    }

    /// <summary>Draws a vertical line plus a draggable box at the selected oscillator's bandgap Eg.</summary>
    private void PositionBandGap()
    {
        if (_vm.SelectedEgWavelengthNm is not double egWl) return;
        if (!PlotEps2.TryGetPlotBoundsInControl(out Rect bounds)) return;
        if (!PlotEps2.TryGetControlPointForData(egWl, 0, out Point egPt)) return;

        double egX = egPt.X;
        if (egX < bounds.Left - 1 || egX > bounds.Right + 1) return; // bandgap off the current view

        _bandGapLine = new Line
        {
            X1 = egX,
            Y1 = bounds.Top,
            X2 = egX,
            Y2 = bounds.Bottom,
            Stroke = new SolidColorBrush(BandGapColor),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 2, 4 },
            IsHitTestVisible = false,
        };
        HandleOverlay.Children.Add(_bandGapLine);

        _bandGapKnob = MakeBoxKnob(new Point(egX, bounds.Bottom), DragKind.BandGap);
        ToolTipService.SetToolTip(_bandGapKnob, "Bandgap Eg (drag to set)");
        HandleOverlay.Children.Add(_bandGapKnob);
    }

    private void RepositionHandlesLive()
    {
        if (_dragKind == DragKind.BandGap)
        {
            RepositionBandGapLive();
            return;
        }

        // Keep the Drude shape knob on the eps-2 curve at its fixed (shortest-wl) energy as Br changes.
        if (_drudeShapeKnob != null
            && _vm.TryGetDrudeShapeHandleData(out double shapeWl, out double shapeEps2)
            && PlotEps2.TryGetControlPointForData(shapeWl, shapeEps2, out Point shapePt))
        {
            PlaceKnob(_drudeShapeKnob, shapePt);
        }

        if (_peakKnob == null) return;
        if (!ComputeHandlePoints(out Point peak, out Point left, out Point right, out bool hasWidth))
            return;

        PlaceKnob(_peakKnob, peak);
        if (hasWidth)
        {
            PlaceKnob(_leftKnob, left);
            PlaceKnob(_rightKnob, right);
            PlaceWidthLine(left, right);
        }
    }

    private void RepositionBandGapLive()
    {
        if (_bandGapKnob == null || _bandGapLine == null) return;
        if (_vm.SelectedEgWavelengthNm is not double egWl) return;
        if (!PlotEps2.TryGetPlotBoundsInControl(out Rect bounds)) return;
        if (!PlotEps2.TryGetControlPointForData(egWl, 0, out Point egPt)) return;

        double egX = egPt.X;
        _bandGapLine.X1 = egX;
        _bandGapLine.Y1 = bounds.Top;
        _bandGapLine.X2 = egX;
        _bandGapLine.Y2 = bounds.Bottom;
        PlaceKnob(_bandGapKnob, new Point(egX, bounds.Bottom));
    }

    // ---- Fit-range window -----------------------------------------------

    private static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

    /// <summary>
    /// Auto Osc: the oscillator networks find the oscillator set for the visible wavelengths. When they are not
    /// bundled, or the data is outside their range, the step-by-step build is offered instead (also on right-click).
    /// </summary>
    private async void AutoOscillator_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) return;

        if (OscillatorEditorViewModel.AiAutoOscAvailable)
        {
            bool placed = false;
            anchor.IsEnabled = false;
            try
            {
                // raises Changed -> OnVmChanged refreshes the plots and the window
                placed = await _vm.AutoPlaceOscillatorsAiAsync();
            }
            catch (Exception ex)
            {
                Services.AppLog.Error("Auto Osc failed.", ex);
            }
            finally
            {
                anchor.IsEnabled = true;
            }
            if (placed) return;
        }

        ShowGaussianPlacementFlyout(anchor);
    }

    private void AutoOscillator_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        e.Handled = true;
        ShowGaussianPlacementFlyout(anchor);
    }

    /// <summary>
    /// Prompts (via a flyout - a ContentDialog can't open another one) for the resolution (eV), then builds
    /// the oscillators from nothing to reproduce the reference on every data wavelength. The resolution is
    /// the narrowest oscillator allowed.
    /// </summary>
    private void ShowGaussianPlacementFlyout(FrameworkElement anchor)
    {
        var box = new NumberBox
        {
            Header = "Resolution (eV)",
            Value = _lastAutoOscResolutionEv,
            SmallChange = 0.05,
            Minimum = 0.01,
            Width = 170,
        };
        var run = new Button
        {
            Content = "Place oscillators",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var panel = new StackPanel { Spacing = 8, MinWidth = 180 };
        panel.Children.Add(new TextBlock
        {
            Text = "The narrowest oscillator allowed. Replaces the oscillators there now.",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        });
        panel.Children.Add(box);
        panel.Children.Add(run);

        var flyout = new Flyout { Content = panel };
        run.Click += (_, _) =>
        {
            double res = double.IsFinite(box.Value) && box.Value > 0 ? box.Value : _lastAutoOscResolutionEv;
            _lastAutoOscResolutionEv = res;
            flyout.Hide();
            // Auto Osc uses every data wavelength: the whole range is shown, so the RMSE and the next Fit cover it too.
            PlotEps2.ZoomExtents();
            // AutoPlaceOscillators raises Changed -> OnVmChanged refreshes plots + the window.
            _vm.AutoPlaceOscillators(res);
        };

        flyout.ShowAt(anchor);
    }

    private void PlaceWidthLine(Point left, Point right)
    {
        if (_widthLine == null) return;
        _widthLine.X1 = left.X;
        _widthLine.Y1 = left.Y;
        _widthLine.X2 = right.X;
        _widthLine.Y2 = right.Y;
    }

    private void PlaceKnob(FrameworkElement? knob, Point center)
    {
        if (knob == null) return;
        Canvas.SetLeft(knob, center.X - KnobSize / 2);
        Canvas.SetTop(knob, center.Y - KnobSize / 2);
        // A knob whose centre is outside the plot's frame is not shown (the one being dragged stays: it holds the pointer).
        bool inside = !PlotEps2.TryGetPlotBoundsInControl(out Rect frame)
            || (center.X >= frame.Left - 2 && center.X <= frame.Right + 2 && center.Y >= frame.Top - 2 && center.Y <= frame.Bottom + 2);
        knob.Visibility = inside || ReferenceEquals(knob, _activeKnob) ? Visibility.Visible : Visibility.Collapsed;
    }

    private Ellipse MakeKnob(Point center, DragKind kind, bool filled)
    {
        var knob = new Ellipse
        {
            Width = KnobSize,
            Height = KnobSize,
            Fill = filled ? new SolidColorBrush(AccentColor) : new SolidColorBrush(Colors.Transparent),
            Stroke = new SolidColorBrush(filled ? Colors.White : AccentColor),
            StrokeThickness = 2,
            Tag = kind,
        };
        PlaceKnob(knob, center);

        knob.PointerPressed += Knob_PointerPressed;
        knob.PointerMoved += Knob_PointerMoved;
        knob.PointerReleased += Knob_PointerReleased;
        return knob;
    }

    private Rectangle MakeBoxKnob(Point center, DragKind kind)
    {
        var knob = new Rectangle
        {
            Width = KnobSize,
            Height = KnobSize,
            RadiusX = 2,
            RadiusY = 2,
            Fill = new SolidColorBrush(BandGapColor),
            Stroke = new SolidColorBrush(Colors.White),
            StrokeThickness = 2,
            Tag = kind,
        };
        PlaceKnob(knob, center);

        knob.PointerPressed += Knob_PointerPressed;
        knob.PointerMoved += Knob_PointerMoved;
        knob.PointerReleased += Knob_PointerReleased;
        return knob;
    }

    private void Knob_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement knob || knob.Tag is not DragKind kind) return;
        _activeKnob = knob;
        _dragKind = kind;
        knob.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Knob_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragKind == DragKind.None || _activeKnob == null) return;

        var pos = e.GetCurrentPoint(HandleOverlay).Position;

        // Constrain to the plot drawing area so values stay on-graph.
        if (PlotEps2.TryGetPlotBoundsInControl(out Rect bounds))
        {
            pos.X = System.Math.Max(bounds.Left, System.Math.Min(bounds.Right, pos.X));
            pos.Y = System.Math.Max(bounds.Top, System.Math.Min(bounds.Bottom, pos.Y));
        }

        if (!PlotEps2.TryGetDataAtControlPoint(pos, out double dataX, out double dataY)) return;

        switch (_dragKind)
        {
            case DragKind.Peak:
                _vm.SetSelectedPeakFromPlot(dataX, dataY);
                if (_vm.IsSelectedManualAmplitude && dataY > 0)
                    _vm.SetSelectedAmplitudeFromPlot(dataY);
                break;
            case DragKind.BandGap:
                _vm.SetSelectedEgFromWavelength(dataX);
                break;
            case DragKind.DrudeShape:
                _vm.SetSelectedDrudeShapeFromPlot(dataX, dataY);
                break;
            default:
                _vm.SetSelectedWidthFromWavelength(dataX);
                break;
        }

        e.Handled = true;
    }

    private void Knob_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_activeKnob != null)
        {
            _activeKnob.ReleasePointerCapture(e.Pointer);
            _activeKnob = null;
        }

        _dragKind = DragKind.None;
        if (_expandAxis) RefreshPlots();   // the plotted limits stood still during the drag
        PositionHandles();
        e.Handled = true;
    }
}
