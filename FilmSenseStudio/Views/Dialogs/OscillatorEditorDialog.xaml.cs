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

    private DragKind _dragKind = DragKind.None;
    private FrameworkElement? _activeKnob;

    private Line? _widthLine;
    private Ellipse? _peakKnob;
    private Ellipse? _leftKnob;
    private Ellipse? _rightKnob;
    private Line? _bandGapLine;
    private Rectangle? _bandGapKnob;
    private Rectangle? _drudeShapeKnob;

    // Absorbing-region edge (nm) to zoom to on open (the fit window then tracks the visible range). NaN = none.
    private readonly double _initialFitMaxNm;
    private double _lastAutoOscResolutionEv = DefaultBroadeningEv;

    public IMaterialModel? ResultMaterial { get; private set; }

    public OscillatorEditorDialog(LayerModel layer, double[] wavelengths, bool createFresh = false,
        double transparentEdgeNm = double.NaN, double[]? measuredWavelengths = null)
    {
        InitializeComponent();

        Title = createFresh ? "Create Dispersion (Oscillator)" : "Edit Dispersion (Oscillator)";

        _vm = new OscillatorEditorViewModel(layer.Material, wavelengths, createFresh, measuredWavelengths);
        Services.OscillatorAiService.Preload();
        DataContext = _vm;

        // The fit honors the VISIBLE (zoomed) wavelengths: drag-zoom on eps-2 to restrict the fit window,
        // double-click to fit the full range. On open, zoom to the absorbing region (shortest wl up to the
        // Cauchy transparent edge) when one is known, so the fit + Auto-Osc default there.
        _initialFitMaxNm = double.IsFinite(transparentEdgeNm) && transparentEdgeNm > 0 ? transparentEdgeNm : double.NaN;

        _vm.Changed += OnVmChanged;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OscillatorEditorViewModel.SelectedOscillator))
                PositionHandles();
        };
        // Commit typed-but-uncommitted NumberBox text (param rows are TwoWay-bound) BEFORE the working
        // material is captured — the primary button does not reliably move focus first.
        PrimaryButtonClick += (_, _) => NumberBoxCommit.CommitAll(this);
        PrimaryButtonClick += (_, _) => ResultMaterial = _vm.Working;

        // Keep eps-1/eps-2 zoom linked, and make the fit window track the visible (zoomed) range.
        PlotEps1.VisibleRangeChanged += (_, _) => { SyncPlotZoom(from: PlotEps1, to: PlotEps2); UpdateFitWindowFromZoom(); };
        PlotEps2.VisibleRangeChanged += (_, _) => { SyncPlotZoom(from: PlotEps2, to: PlotEps1); UpdateFitWindowFromZoom(); };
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
            // The oscillator networks read the whole curve (the transparent part sets the background), so with them
            // the editor opens on the full range; without them it opens on the absorbing region as before.
            if (!OscillatorEditorViewModel.AiAutoOscAvailable &&
                double.IsFinite(_initialFitMaxNm) && double.IsFinite(dataMin) && _initialFitMaxNm > dataMin)
                PlotEps2.SetVisibleXRange(dataMin, _initialFitMaxNm); // zoom to absorbing region -> drives the fit window
            else
            {
                PlotEps1.ZoomExtents();
                PlotEps2.ZoomExtents();
            }
            PositionHandles();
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
    }

    /// <summary>The fit honors the currently-visible (zoomed) wavelengths: push the eps-2 plot's visible X
    /// range into the VM as the fit window, or clear it (fit everything) when zoomed to full extents.</summary>
    private void UpdateFitWindowFromZoom()
    {
        var (lo, hi) = PlotEps2.VisibleXRange;
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || hi <= lo) { _vm.ClearFitRange(); return; }

        double dataMin = _vm.Wavelengths.Count > 0 ? _vm.Wavelengths.Min() : double.NaN;
        double dataMax = _vm.Wavelengths.Count > 0 ? _vm.Wavelengths.Max() : double.NaN;
        if (double.IsFinite(dataMin) && double.IsFinite(dataMax) && lo <= dataMin && hi >= dataMax)
            _vm.ClearFitRange();   // at (or beyond) full extents => no window
        else
            _vm.SetFitRange(lo, hi);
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

    private void FitCheck_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var menu = new MenuFlyout();
        var enable = new MenuFlyoutItem { Text = "Fit all parameters" };
        enable.Click += (_, _) => _vm.SetAllFitFlags(true);
        var disable = new MenuFlyoutItem { Text = "Fix all parameters" };
        disable.Click += (_, _) => _vm.SetAllFitFlags(false);
        menu.Items.Add(enable);
        menu.Items.Add(disable);

        if (sender is FrameworkElement fe)
        {
            if (args.TryGetPosition(fe, out var pos)) menu.ShowAt(fe, pos);
            else menu.ShowAt(fe);
        }

        args.Handled = true;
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
        return 1240.0 / (0.5 * (lo + hi));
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

        var (e1, e2) = _vm.ComputeEps(_vm.Working);

        var eps1Series = new List<PlotSeries>
        {
            new() { X = wl, Y = e1, Name = "eps-1 (model)", Color = Colors.DeepSkyBlue, Thickness = 2.2 },
        };
        var eps2Series = new List<PlotSeries>
        {
            new() { X = wl, Y = e2, Name = "eps-2 (model)", Color = Colors.DeepSkyBlue, Thickness = 2.2 },
        };

        if (_vm.HasReference)
        {
            var (r1, r2) = _vm.ReferenceEps();
            eps1Series.Add(new PlotSeries { X = wl, Y = r1, Name = "reference", Color = Colors.Orange, Thickness = 2.0, IsDashed = true });
            eps2Series.Add(new PlotSeries { X = wl, Y = r2, Name = "reference", Color = Colors.Orange, Thickness = 2.0, IsDashed = true });
        }

        PlotEps1.SetSeriesAndRedraw(eps1Series, "Wavelength [nm]", "eps-1");
        PlotEps2.SetSeriesAndRedraw(eps2Series, "Wavelength [nm]", "eps-2");
        SyncPlotZoom(from: PlotEps1, to: PlotEps2);
    }

    /// <summary>Keeps eps-1 and eps-2 x-axis zoom linked (drag-zoom, double-click extents).</summary>
    private void SyncPlotZoom(ScatterPlot from, ScatterPlot to)
    {
        if (_syncingPlotZoom) return;

        _syncingPlotZoom = true;
        try
        {
            var (min, max) = from.VisibleXRange;
            if (double.IsFinite(min) && double.IsFinite(max) && max > min)
                to.SetVisibleXRange(min, max);
            else
                to.ZoomExtents();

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

        // The bandgap line/knob first, then the FWHM/peak/shape knobs.
        PositionBandGap();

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
    /// bundled, or the data is outside their range, the Gaussian placement is offered instead (also on right-click).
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
    /// Prompts (via a flyout - a ContentDialog can't open another one) for the oscillator resolution
    /// (eV), then auto-places Gaussian oscillators within the draggable fit-range window. The resolution
    /// is the inter-oscillator spacing, the Gaussian broadening, and twice the onset-search slide step.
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
            Text = "Spacing between oscillators and their broadening.",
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
            // AutoPlaceOscillatorsInFitRange raises Changed -> OnVmChanged refreshes plots + the window.
            _vm.AutoPlaceOscillatorsInFitRange(res);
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

    private static void PlaceKnob(FrameworkElement? knob, Point center)
    {
        if (knob == null) return;
        Canvas.SetLeft(knob, center.X - KnobSize / 2);
        Canvas.SetTop(knob, center.Y - KnobSize / 2);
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
        PositionHandles();
        e.Handled = true;
    }
}
