using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace FilmSenseStudio.Controls;

/// <summary>
/// Canvas-drawn line / scatter chart for WinUI 3: a left and an optional right Y axis, drag-to-zoom
/// along X and a movable legend. It draws whatever <see cref="PlotSeries"/> it is handed.
/// </summary>
public sealed partial class ScatterPlot : UserControl
{
    // Tick counts the automatic axes aim for (NiceAxis snaps the spacing to the 1-2-5 series).
    private const int XTickTarget = 7;
    private const int YTickTarget = 6;

    // Frame insets inside the canvas, in logical pixels (exports scale them).
    private const double InsetLeft = 62;        // right-aligned Y values end 11 px before the frame
    private const double InsetTop = 12;
    private const double InsetBottomMin = 26;   // grows with the tick font; see PlotArea
    private const double InsetRight = 16;
    private const double InsetRightDual = 56;   // room for the right-axis values

    private readonly Rectangle _rubberBand;

    private AxisSpan _zoomX = AxisSpan.None;    // user X zoom (drawn units); unset = data extents
    private AxisSpan _shownX = AxisSpan.None;   // axis ranges of the last draw
    private AxisSpan _shownY1 = AxisSpan.None;
    private AxisSpan _shownY2 = AxisSpan.None;

    /// <summary>An interval on one axis in drawn (log / eV transformed) units; NaN ends mean unset.</summary>
    private struct AxisSpan
    {
        public double Lo;
        public double Hi;

        public AxisSpan(double lo, double hi)
        {
            Lo = lo;
            Hi = hi;
        }

        public static AxisSpan None => new(double.NaN, double.NaN);
    }

    // ---- Log axes (data transformed to log10 space internally; the public
    // API — custom scales, cursors, VisibleXRange — stays in REAL units) ----
    private bool _logX, _logY1, _logY2;

    /// <summary>Log10 X axis (positive data only). Toggling resets the zoom (and turns the
    /// photon-energy X mode off — the two X transforms are exclusive).</summary>
    public bool LogX
    {
        get => _logX;
        set
        {
            if (_logX == value) return;
            _logX = value;
            if (value) _energyX = false;
            _zoomX.Lo = double.NaN;
            _zoomX.Hi = double.NaN;
            UserXScaleActive = false;   // the stored manual range lives in the OLD transform space
            UpdateXTitleForMode();
            Redraw();
            VisibleRangeChanged?.Invoke(this, EventArgs.Empty);   // the reset shows the full range (hosts' fit windows)
        }
    }

    public bool LogYPrimary
    {
        get => _logY1;
        set
        {
            if (_logY1 == value) return;
            _logY1 = value;
            Redraw();
        }
    }

    public bool LogYSecondary
    {
        get => _logY2;
        set
        {
            if (_logY2 == value) return;
            _logY2 = value;
            Redraw();
        }
    }

    /// <summary>hc in eV·nm, the photon-energy axis's conversion (E = hc/λ). A host whose model converts with another
    /// value (the oscillator model: 1240) sets that one, so an energy reads the same on the axis as in the model.</summary>
    public double EnergyAxisHcEvNm { get; set; } = 1239.84193;

    private bool _energyX;

    /// <summary>Photon-energy X axis: the wavelength axis IS re-plotted in eV (E = hc/λ), not a
    /// second scale. Toggling resets the zoom and swaps the X title.</summary>
    public bool ShowEnergyScale
    {
        get => _energyX;
        set
        {
            if (_energyX == value) return;
            _energyX = value;
            if (value) _logX = false;
            _zoomX.Lo = double.NaN;
            _zoomX.Hi = double.NaN;
            UserXScaleActive = false;   // the stored manual range lives in the OLD transform space
            UpdateXTitleForMode();
            Redraw();
            VisibleRangeChanged?.Invoke(this, EventArgs.Empty);   // the reset shows the full range (hosts' fit windows)
        }
    }

    // A title edited while the eV axis is on belongs to that axis only, so the nm axis never inherits an eV title.
    private void UpdateXTitleForMode()
        => XAxisTitle = _energyX ? (_customEnergyXTitle ?? "Photon energy [eV]") : (_customXTitle ?? _autoXTitle);

    private static double L10(double v) => v > 0 ? Math.Log10(v) : double.NaN;
    private double TX(double v) => _energyX ? (v > 0 ? EnergyAxisHcEvNm / v : double.NaN) : _logX ? L10(v) : v;
    private double TY1(double v) => _logY1 ? L10(v) : v;
    private double TY2(double v) => _logY2 ? L10(v) : v;
    private double TYa(double v, bool secondary) => secondary ? TY2(v) : TY1(v);

    // The photon-energy transform is its own inverse (E = hc/λ ⇔ λ = hc/E).
    private double InvX(double v) => _energyX ? (v > 0 ? EnergyAxisHcEvNm / v : double.NaN) : _logX ? Math.Pow(10, v) : v;
    private double InvY1(double v) => _logY1 ? Math.Pow(10, v) : v;
    private double InvY2(double v) => _logY2 ? Math.Pow(10, v) : v;

    /// <summary>X in DISPLAY units (eV when the photon-energy axis is on, else the real value).</summary>
    private double DisplayX(double realX) => _energyX ? (realX > 0 ? EnergyAxisHcEvNm / realX : double.NaN) : realX;

    // In energy mode the transformed values already ARE the displayed eV numbers. Tick labels show as many decimals
    // as their spacing needs (0.0002 apart: 4), at least the usual 2 (X) or 3 (Y, eV), trailing zeros dropped.
    private string FmtX(double v, double step) => _logX ? FmtLog(v) : v.ToString(TickFormat(step, _energyX ? 3 : 2));
    private string FmtY1(double v, double step) => _logY1 ? FmtLog(v) : v.ToString(TickFormat(step, 3));
    private string FmtY2(double v, double step) => _logY2 ? FmtLog(v) : v.ToString(TickFormat(step, 3));

    /// <summary>"0.###" with enough places to tell ticks <paramref name="step"/> apart: the fewest decimals that
    /// write the step exactly (0.25 → 2, 0.0002 → 4), and never fewer than <paramref name="usual"/>.</summary>
    private static string TickFormat(double step, int usual)
    {
        int d = 0;
        if (step > 0 && double.IsFinite(step))
            for (d = Math.Max(0, (int)Math.Ceiling(-Math.Log10(step) - 1e-9)); d < 12; d++)
                if (Math.Abs(Math.Round(step, d) - step) <= step * 1e-6) break;
        return "0." + new string('#', Math.Max(d, usual));
    }

    /// <summary>A positive value rounded to 2 significant figures (0.03333 → 0.033); anything else unchanged.</summary>
    private static double TwoFigures(double v)
    {
        if (!(v > 0) || !double.IsFinite(v)) return v;
        double unit = Math.Pow(10, Math.Floor(Math.Log10(v)) - 1);
        return Math.Round(v / unit) * unit;
    }

    private static string FmtLog(double logValue)
    {
        double v = Math.Pow(10, logValue);
        if (Math.Abs(logValue) >= 5) return v.ToString("0.#e+0");
        return v >= 1 ? v.ToString("0.###") : v.ToString("0.#####");
    }

    // ---- Plot appearance (fonts / colors / gridlines; Axis Options) ----
    public PlotAppearance Appearance { get; } = new();

    private FontFamily? _defaultTitleFontFamily;
    private Brush? _defaultFgTitle, _defaultFgX, _defaultFgPy, _defaultFgSy;

    /// <summary>Pushes <see cref="Appearance"/> into the title TextBlocks and redraws (tick text
    /// and gridlines pick it up during the redraw).</summary>
    public void ApplyAppearance()
    {
        var font = ResolveFont(Appearance.FontFamilyName) ?? _defaultTitleFontFamily;
        Brush? custom = Appearance.TextColor is { } c ? new SolidColorBrush(c) : null;
        double axisSize = Appearance.TitleSize ?? 13;

        TitleText.FontFamily = font;
        XTitleText.FontFamily = font;
        PrimaryYTitleText.FontFamily = font;
        SecondaryYTitleText.FontFamily = font;
        TitleText.FontSize = Appearance.PlotTitleSize ?? axisSize + 2;
        XTitleText.FontSize = axisSize;
        PrimaryYTitleText.FontSize = axisSize;
        SecondaryYTitleText.FontSize = axisSize;
        TitleText.Foreground = custom ?? _defaultFgTitle;
        XTitleText.Foreground = custom ?? _defaultFgX;
        PrimaryYTitleText.Foreground = custom ?? _defaultFgPy;
        SecondaryYTitleText.Foreground = custom ?? _defaultFgSy;
        UpdateLegend();
        Redraw();
    }

    /// <summary>Bundled fonts by display name (files ship in Assets/Fonts).</summary>
    private static readonly Dictionary<string, FontFamily> BundledFonts = new()
    {
        ["FilmSense Light"] = new FontFamily("ms-appx:///Assets/Fonts/FilmSense-LightStandard.ttf#FilmSense Light"),
        ["FilmSense Light Wide"] = new FontFamily("ms-appx:///Assets/Fonts/FilmSense-LightWide.ttf#FilmSense Light Wide"),
        ["FilmSense Display"] = new FontFamily("ms-appx:///Assets/Fonts/FilmSense-Display.ttf#FilmSense Display"),
        ["Google Sans"] = new FontFamily("ms-appx:///Assets/Fonts/GoogleSansFlex_24pt-Regular.ttf#Google Sans Flex 24pt"),
    };

    private static FontFamily? ResolveFont(string? name)
        => string.IsNullOrWhiteSpace(name) ? null
            : BundledFonts.TryGetValue(name!, out var bundled) ? bundled
            : new FontFamily(name);

    /// <summary>Manual tick increments in the axis's DISPLAYED units (NaN = automatic).</summary>
    public double XTickIncrement { get; set; } = double.NaN;
    public double Y1TickIncrement { get; set; } = double.NaN;
    public double Y2TickIncrement { get; set; } = double.NaN;

    /// <summary>Legend styling / membership (see the Legend editor and the "/" name prefix).</summary>
    public PlotLegendOptions LegendOptions { get; } = new();

    // ---- Cursors (hover readout / draggable pair with delta readout) ----
    private int _cursorMode;              // 0 off, 1 hover readout, 2 cursor pair
    private double _cursX1 = double.NaN;  // real data X
    private double _cursX2 = double.NaN;
    private int _dragCursor;              // 1 / 2 while dragging a pair cursor
    private Line? _cursLine1, _cursLine2;
    private TextBlock? _cursReadout;
    private Line? _hoverV, _hoverH;
    private Border? _hoverBox;
    private TextBlock? _hoverText;

    /// <summary>Draggable text annotations (primary-axis data coordinates).</summary>
    public List<PlotTextAnnotation> TextAnnotations { get; } = new();

    /// <summary>X intervals painted behind the curves.</summary>
    public List<PlotShadedRegion> ShadedRegions { get; } = [];

    /// <summary>Small labeled markers (e.g. peak labels): data coords on the given Y axis.</summary>
    public List<(double X, double Y, string Label, string YAxisId)> PointAnnotations { get; } = new();

    // User-customized titles (null = automatic) and the last host-supplied X / plot titles.
    private string _autoXTitle = "Wavelength [nm]";
    private string _autoDataTitle = string.Empty;
    private string? _customXTitle;
    private string? _customEnergyXTitle;
    private string? _customY1Title;
    private string? _customY2Title;
    private string? _customDataTitle;
    private bool _hasSecondaryDrawn;

    private ZoomGesture _gesture;

    private readonly TranslateTransform _legendOffset = new();
    private (Point Pointer, double X, double Y)? _legendGrab;   // set while the legend is being dragged

    /// <summary>Left-button gesture on the plot surface. The three flags are tracked independently.</summary>
    private struct ZoomGesture
    {
        public bool Armed;       // pressed, not yet moved far enough to count as a drag
        public bool Active;      // drag-zoom band on screen
        public bool Selecting;   // range-selection band on screen
        public double AnchorPx;  // press X, pinned into the frame

        public readonly bool Busy => Armed || Active || Selecting;
    }

    public ScatterPlot()
    {
        InitializeComponent();
        _rubberBand = CreateRubberBand();
        RememberDefaultTitleLook();
        HookSurfaceEvents();
        HookLegendEvents();
        BuildContextMenu();
    }

    private static Rectangle CreateRubberBand() => new()
    {
        Stroke = new SolidColorBrush(Colors.Gray),
        StrokeThickness = 1,
        StrokeDashArray = new DoubleCollection { 4, 4 },
        Fill = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80)),
        Visibility = Visibility.Collapsed,
    };

    private void RememberDefaultTitleLook()
    {
        _defaultTitleFontFamily = TitleText.FontFamily;
        _defaultFgTitle = TitleText.Foreground;
        _defaultFgX = XTitleText.Foreground;
        _defaultFgPy = PrimaryYTitleText.Foreground;
        _defaultFgSy = SecondaryYTitleText.Foreground;
    }

    private void HookSurfaceEvents()
    {
        PlotCanvas.SizeChanged += (_, _) => Redraw();
        CreateHoverTimers();

        PlotCanvas.PointerPressed += PlotCanvas_PointerPressed;
        PlotCanvas.PointerMoved += PlotCanvas_PointerMoved;
        PlotCanvas.PointerReleased += PlotCanvas_PointerReleased;
        PlotCanvas.PointerCaptureLost += (_, _) => AbandonGesture();
        PlotCanvas.PointerCanceled += (_, _) => AbandonGesture();
        PlotCanvas.DoubleTapped += (_, e) => OnPlotDoubleTapped(e);
        PlotCanvas.RightTapped += PlotCanvas_RightTapped;
        PlotCanvas.PointerExited += (_, _) => HideHover();
        FreezeFeedWhilePressed(PlotCanvas);

        // A double-tap anywhere else on the control behaves the same.
        DoubleTapped += (_, e) => OnPlotDoubleTapped(e);
        ActualThemeChanged += (_, _) => Redraw();
    }

    private void OnPlotDoubleTapped(DoubleTappedRoutedEventArgs e)
    {
        if (DoubleTapOverride is null)
        {
            ZoomExtents();
            e.Handled = true;   // the canvas's double-tap also bubbles to the control's own handler
            return;
        }

        DoubleTapOverride();
        e.Handled = true;
    }

    /// <summary>
    /// The default cursor mode's dwell readout: resting the pointer about a second shows x / y, which then follows
    /// slow movement and goes away on a quick flick, a press, leaving the plot, or six still seconds.
    /// </summary>
    private void CreateHoverTimers()
    {
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _hoverDwellTimer = OneShotTimer(queue, 1.0, () =>
        {
            if (_cursorMode != 0 || _gesture.Busy) return;
            _hoverDwellActive = true;
            UpdateHoverReadout(_lastHoverPos);
            _hoverStickyTimer!.Stop();
            _hoverStickyTimer.Start();
        });
        _hoverStickyTimer = OneShotTimer(queue, 6.0, HideHover);
    }

    private static Microsoft.UI.Dispatching.DispatcherQueueTimer OneShotTimer(
        Microsoft.UI.Dispatching.DispatcherQueue queue, double seconds, Action elapsed)
    {
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(seconds);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => elapsed();
        return timer;
    }

    /// <summary>
    /// Holds the live feed from any press until shortly after the pointer lifts or leaves, so a right-tap or a legend
    /// click survives the per-frame rebuild (an open menu keeps it held; see ScheduleResume / _menuOpen).
    /// handledEventsToo, because the element's own handlers may already have marked the press handled.
    /// </summary>
    private void FreezeFeedWhilePressed(UIElement surface)
    {
        surface.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => SuspendRedraw()), true);
        surface.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => ScheduleResume(250)), true);
        surface.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => ScheduleResume(250)), true);
        surface.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => ScheduleResume(250)), true);
        surface.PointerExited += (_, _) => ScheduleResume(250);
    }

    private void HookLegendEvents()
    {
        // An outside legend reserves its measured width, which fonts, entries and export scaling all change.
        LegendBorder.SizeChanged += (_, _) =>
        {
            if (LegendOptions.OutsideRight) Redraw();
        };

        LegendBorder.RenderTransform = _legendOffset;
        LegendBorder.PointerPressed += Legend_PointerPressed;
        LegendBorder.PointerMoved += Legend_PointerMoved;
        LegendBorder.PointerReleased += Legend_PointerReleased;
        LegendBorder.PointerCaptureLost += (_, _) => _legendGrab = null;   // e.g. a dialog opened mid-drag
        LegendBorder.PointerCanceled += (_, _) => _legendGrab = null;
        LegendBorder.RightTapped += async (_, e) =>
        {
            e.Handled = true;
            await ShowLegendEditorAsync();
        };
        FreezeFeedWhilePressed(LegendBorder);
    }

    // ==================================================================
    // Dependency properties
    // ==================================================================
    private static DependencyProperty Register<T>(string name, T fallback, PropertyChangedCallback? changed = null)
        => DependencyProperty.Register(name, typeof(T), typeof(ScatterPlot),
            changed is null ? new PropertyMetadata(fallback) : new PropertyMetadata(fallback, changed));

    private T Read<T>(DependencyProperty property) => (T)GetValue(property);

    public static readonly DependencyProperty SeriesProperty =
        Register<IEnumerable<PlotSeries>?>(nameof(Series), null, OnSeriesChanged);

    public static readonly DependencyProperty XAxisTitleProperty = Register(nameof(XAxisTitle), "Wavelength [nm]");
    public static readonly DependencyProperty DataTitleProperty = Register(nameof(DataTitle), string.Empty);
    public static readonly DependencyProperty PrimaryYAxisTitleProperty = Register(nameof(PrimaryYAxisTitle), string.Empty);
    public static readonly DependencyProperty SecondaryYAxisTitleProperty = Register(nameof(SecondaryYAxisTitle), string.Empty);

    public static readonly DependencyProperty ShowSecondaryAxisProperty =
        Register(nameof(ShowSecondaryAxis), false, OnShowSecondaryAxisChanged);

    public static readonly DependencyProperty ShowLegendProperty = Register(nameof(ShowLegend), false, OnShowLegendChanged);
    public static readonly DependencyProperty AutoAxisFromSeriesProperty = Register(nameof(AutoAxisFromSeries), true);

    /// <summary>The curves on display; assigning a new sequence refreshes titles, legend and plot.</summary>
    public IEnumerable<PlotSeries>? Series
    {
        get => Read<IEnumerable<PlotSeries>?>(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public string XAxisTitle
    {
        get => Read<string>(XAxisTitleProperty);
        set => SetValue(XAxisTitleProperty, value);
    }

    public string DataTitle
    {
        get => Read<string>(DataTitleProperty);
        set => SetValue(DataTitleProperty, value);
    }

    public string PrimaryYAxisTitle
    {
        get => Read<string>(PrimaryYAxisTitleProperty);
        set => SetValue(PrimaryYAxisTitleProperty, value);
    }

    public string SecondaryYAxisTitle
    {
        get => Read<string>(SecondaryYAxisTitleProperty);
        set => SetValue(SecondaryYAxisTitleProperty, value);
    }

    public bool ShowSecondaryAxis
    {
        get => Read<bool>(ShowSecondaryAxisProperty);
        set => SetValue(ShowSecondaryAxisProperty, value);
    }

    public bool ShowLegend
    {
        get => Read<bool>(ShowLegendProperty);
        set => SetValue(ShowLegendProperty, value);
    }

    /// <summary>When true the Y titles (and the right axis's visibility) follow the series.</summary>
    public bool AutoAxisFromSeries
    {
        get => Read<bool>(AutoAxisFromSeriesProperty);
        set => SetValue(AutoAxisFromSeriesProperty, value);
    }

    // Manual Y bounds in real (untransformed) units; NaN leaves that end automatic.
    public double PrimaryYAxisMinOverride { get; set; } = double.NaN;
    public double PrimaryYAxisMaxOverride { get; set; } = double.NaN;
    public double SecondaryYAxisMinOverride { get; set; } = double.NaN;
    public double SecondaryYAxisMaxOverride { get; set; } = double.NaN;

    /// <summary>True while the Custom Scale dialog holds a MANUAL X range. A user-fixed scale
    /// stays fixed until turned off (boxes cleared to auto, Zoom extents, or an axis-transform
    /// toggle) — presenting new data, even with a different axis meaning, must not rescale it.</summary>
    public bool UserXScaleActive { get; private set; }

    /// <summary>True while the Custom Scale dialog holds a MANUAL primary-Y range. Programmatic
    /// auto-scalers (e.g. the factory live-spectrum sticky scale) must leave the Y overrides
    /// alone while this is set; it clears when the user empties the boxes back to auto.</summary>
    public bool UserPrimaryYScaleActive { get; private set; }

    // ==================================================================
    // Public API
    // ==================================================================
    public void SetSeriesAndRedraw(IEnumerable<PlotSeries> series, string xAxisTitle, string dataTitle)
    {
        // While the feed is frozen (menu open on a live plot) only the newest update is kept; ResumeRedraw applies it,
        // so the menu stays usable and Copy Data works on the frame that is on screen.
        if (_redrawSuspended)
        {
            (_pendingSeries, _pendingXTitle, _pendingDataTitle) = (series, xAxisTitle, dataTitle);
            _hasPendingSeries = true;
            return;
        }

        // A different X quantity (say wavelength, then a "C" trajectory) leaves the old zoom pointing at nothing, so
        // the data extents come back. A scale the user typed into Custom Scale is kept until they release it.
        bool xQuantityChanged = !string.Equals(_autoXTitle, xAxisTitle, StringComparison.Ordinal);
        if (xQuantityChanged && !UserXScaleActive) _zoomX = AxisSpan.None;

        _autoXTitle = xAxisTitle;
        UpdateXTitleForMode();
        _autoDataTitle = dataTitle;
        DataTitle = _customDataTitle ?? dataTitle;
        Series = series is null ? new List<PlotSeries>() : series.ToList();   // a new list: its change callback redraws
    }

    /// <summary>Raised when the plot surface receives a pointer press (before drag-zoom begins).</summary>
    public event PointerEventHandler? PlotPointerPressed;

    /// <summary>Raised after the visible X range changes (drag-zoom or zoom-extents).</summary>
    public event EventHandler? VisibleRangeChanged;

    /// <summary>
    /// Opt-in: enables Shift+drag interval selection and Ctrl+click point selection. When false
    /// (the default) the control behaves exactly as before (plain drag-zoom on X only).
    /// </summary>
    public bool RangeSelectEnabled { get; set; }

    /// <summary>
    /// Modifier that arms range-selection. Default <see cref="Windows.System.VirtualKeyModifiers.Shift"/>
    /// (Shift+drag selects, plain drag zooms). When set to <see cref="Windows.System.VirtualKeyModifiers.None"/>,
    /// a PLAIN drag (no modifier) selects a range and drag-zoom is suppressed.
    /// </summary>
    public Windows.System.VirtualKeyModifiers RangeSelectModifier { get; set; } = Windows.System.VirtualKeyModifiers.Shift;

    /// <summary>Raised after a Shift+drag interval selection completes (data X bounds, ascending).</summary>
    public event EventHandler<(double X0, double X1)>? RangeSelected;

    /// <summary>Raised on a Ctrl+click point pick (data X, and whether to add to an existing selection).</summary>
    public event EventHandler<(double DataX, bool AddToSelection)>? PointSelected;

    /// <summary>Shows the full data range again; this is also how a manual Custom Scale X range is released.</summary>
    public void ZoomExtents()
    {
        ReleaseXZoom();
        Redraw();
        VisibleRangeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseXZoom()
    {
        _zoomX = AxisSpan.None;
        UserXScaleActive = false;
    }

    /// <summary>The current visible X range in REAL data units, ascending (drawn axis range, honoring zoom).</summary>
    public (double min, double max) VisibleXRange
    {
        get
        {
            // An empty plot's placeholder axes (EmptyAxes) are not a data range.
            if (Series is not { } all || !all.Any(s => s.X.Length > 0)) return (double.NaN, double.NaN);
            var (a, b) = GetCurrentVisibleXRange();
            // An eV axis starting at 0 eV reaches infinite wavelength: the longest X plotted stands in for that end.
            double p = _energyX && a <= 0 && TrySpan(all.SelectMany(s => s.X), out _, out double longest) ? longest : InvX(a);
            double q = InvX(b);
            return p <= q ? (p, q) : (q, p);   // eV runs opposite to wavelength
        }
    }

    /// <summary>Programmatically sets the visible X range (in real data units) and redraws.</summary>
    public void SetVisibleXRange(double min, double max)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || max <= min) return;
        double a = TX(min), b = TX(max);   // reversed on an eV axis
        if (!double.IsFinite(a) || !double.IsFinite(b) || a == b) return;
        _zoomX = new AxisSpan(Math.Min(a, b), Math.Max(a, b));
        Redraw();
        VisibleRangeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Zooms as another plot of the same X values is zoomed: to its zoomed range, or out to the data extents when it
    /// is not zoomed (the two then choose the same axis and the same ticks). The zoom is taken as drawn, so an eV
    /// axis that starts at 0 eV, which no wavelength reaches, is matched too.
    /// </summary>
    public void MatchXZoom(ScatterPlot other)
    {
        bool zoomed = other._zoomX.Hi > other._zoomX.Lo;
        if (zoomed && (other._energyX != _energyX || other._logX != _logX || other.EnergyAxisHcEvNm != EnergyAxisHcEvNm))
        {
            // another X transform: through the real values
            var (lo, hi) = other.VisibleXRange;
            if (double.IsFinite(lo) && double.IsFinite(hi) && hi > lo)
            {
                SetVisibleXRange(lo, hi);
                return;
            }

            zoomed = false;
        }

        _zoomX = zoomed ? other._zoomX : AxisSpan.None;
        Redraw();
        VisibleRangeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Maps a pointer position (relative to the plot canvas) to data coordinates using the
    /// last-drawn primary axis ranges. Returns false if no plot has been drawn yet.
    /// </summary>
    public bool TryGetDataAt(Point canvasPos, out double dataX, out double dataY)
    {
        dataX = dataY = double.NaN;
        if (!double.IsFinite(_shownX.Lo) || !double.IsFinite(_shownX.Hi) ||
            !double.IsFinite(_shownY1.Lo) || !double.IsFinite(_shownY1.Hi))
            return false;

        var r = PlotArea(_hasSecondaryDrawn);
        if (r.Width <= 0 || r.Height <= 0) return false;

        double tx = (canvasPos.X - r.Left) / r.Width;
        double ty = (canvasPos.Y - r.Top) / r.Height;
        dataX = InvX(_shownX.Lo + tx * (_shownX.Hi - _shownX.Lo));
        dataY = InvY1(_shownY1.Hi - ty * (_shownY1.Hi - _shownY1.Lo));
        return true;
    }

    /// <summary>Maps a pointer position relative to this control to data coordinates.</summary>
    public bool TryGetDataAtControlPoint(Point controlPos, out double dataX, out double dataY)
    {
        dataX = dataY = double.NaN;
        try
        {
            var gt = TransformToVisual(PlotCanvas);
            return TryGetDataAt(gt.TransformPoint(controlPos), out dataX, out dataY);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Maps data coordinates (primary axis) to a position relative to this control.</summary>
    public bool TryGetControlPointForData(double dataX, double dataYPrimary, out Point controlPoint)
    {
        controlPoint = default;
        if (!double.IsFinite(_shownX.Lo) || !double.IsFinite(_shownX.Hi) ||
            !double.IsFinite(_shownY1.Lo) || !double.IsFinite(_shownY1.Hi))
            return false;

        var r = PlotArea(_hasSecondaryDrawn);
        if (r.Width <= 0 || r.Height <= 0) return false;

        double tx = (TX(dataX) - _shownX.Lo) / (_shownX.Hi - _shownX.Lo);
        double ty = (_shownY1.Hi - TY1(dataYPrimary)) / (_shownY1.Hi - _shownY1.Lo);
        double cx = r.Left + tx * r.Width;
        double cy = r.Top + ty * r.Height;

        try
        {
            var gt = PlotCanvas.TransformToVisual(this);
            controlPoint = gt.TransformPoint(new Point(cx, cy));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The drawn primary Y-axis range (after last redraw).</summary>
    public bool TryGetPrimaryYRange(out double min, out double max)
    {
        min = _shownY1.Lo;
        max = _shownY1.Hi;
        return double.IsFinite(min) && double.IsFinite(max) && max > min;
    }

    /// <summary>The plot drawing area (axis box) in this control's coordinate space.</summary>
    public bool TryGetPlotBoundsInControl(out Rect bounds)
    {
        bounds = default;
        if (!TryGetControlPointForData(InvX(_shownX.Lo), InvY1(_shownY1.Hi), out var upperLeft)
            || !TryGetControlPointForData(InvX(_shownX.Hi), InvY1(_shownY1.Lo), out var lowerRight))
            return false;

        bounds = new Rect(
            Math.Min(upperLeft.X, lowerRight.X), Math.Min(upperLeft.Y, lowerRight.Y),
            Math.Abs(lowerRight.X - upperLeft.X), Math.Abs(lowerRight.Y - upperLeft.Y));
        return bounds.Width > 0 && bounds.Height > 0;
    }

    // ==================================================================
    // Property change handlers
    // ==================================================================
    private static void OnSeriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ScatterPlot)d).RefreshForNewSeries();

    private static void OnShowSecondaryAxisChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ScatterPlot)d).SecondaryYTitleText.Visibility = e.NewValue is true ? Visibility.Visible : Visibility.Collapsed;

    private static void OnShowLegendChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ScatterPlot)d).UpdateLegend();

    private void RefreshForNewSeries()
    {
        UpdateAxesFromSeries();
        UpdateLegend();
        Redraw();
    }

    /// <summary>Y titles from the first left-axis and first right-axis series (custom titles win).</summary>
    private void UpdateAxesFromSeries()
    {
        if (!AutoAxisFromSeries) return;

        PlotSeries? left = null, right = null;
        foreach (var s in Series ?? Enumerable.Empty<PlotSeries>())
        {
            if (IsSecondary(s.YAxisId)) right ??= s;
            else left ??= s;
            if (left is not null && right is not null) break;
        }

        PrimaryYAxisTitle = _customY1Title ?? (left is null ? string.Empty : AxisTitleFor(left));
        bool dual = right is not null;
        SecondaryYAxisTitle = dual ? _customY2Title ?? AxisTitleFor(right!) : string.Empty;
        ShowSecondaryAxis = dual;
    }

    private static string AxisTitleFor(PlotSeries s)
        => WithUnits(string.IsNullOrWhiteSpace(s.YAxisLabel) ? s.Name : s.YAxisLabel!);

    private static readonly Dictionary<string, string> TitlesWithUnits = new(StringComparer.Ordinal)
    {
        ["N"] = "N [-]",
        ["C"] = "C [-]",
        ["S"] = "S [-]",
        ["DOP"] = "Degree of Polarization [-]",
        ["n"] = "Index, n",
        ["k"] = "Extinction Coefficient, k",
        ["e1"] = "Dielectric Function, e1",
        ["e2"] = "Dielectric Function, e2",
        ["R"] = "Reflectance, R",
        ["T"] = "Transmittance, T",
        ["Rp"] = "Reflectance, Rp",
        ["Rs"] = "Reflectance, Rs",
        ["Tp"] = "Transmittance, Tp",
        ["Ts"] = "Transmittance, Ts",
        ["|rp|"] = "Amplitude, |rp|",
        ["|rs|"] = "Amplitude, |rs|",
        ["|tp|"] = "Amplitude, |tp|",
        ["|ts|"] = "Amplitude, |ts|",
    };

    /// <summary>The display title for a channel label, units included ("n" → "Index, n"); unknown labels pass
    /// through. Internal so Plot Studio's automatic plot titles use the same wording.</summary>
    internal static string WithUnits(string label)
        => label is not null && TitlesWithUnits.TryGetValue(label, out var titled) ? titled : label!;

    /// <summary>
    /// The rotated Y titles have no fixed width (one would clip long titles, which lay out horizontally before the
    /// rotation), so equal negative side margins shrink each title's column to a narrow gutter while the whole text
    /// still renders, centered, across it.
    /// </summary>
    private void YTitle_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not TextBlock title) return;
        double side = RotatedTitleSideMargin(title.FontSize, title.ActualWidth);
        if (Math.Abs(title.Margin.Left - side) > 0.5) title.Margin = new Thickness(side, 0, side, 0);
    }

    // Gutter ≈ 1.6 line heights; the overflow beyond it is split between the two sides.
    private static double RotatedTitleSideMargin(double fontSize, double textWidth)
        => Math.Max(0, textWidth - Math.Ceiling(fontSize * 1.6)) * -0.5;

    // ==================================================================
    // Per-series color overrides (double-click a legend row): keyed by
    // series NAME so they survive host redraws that rebuild the series.
    // ==================================================================

    private readonly Dictionary<string, Color> _seriesColorOverrides = new();

    /// <summary>Raised when a series color override is set or cleared (hosts refresh swatches).</summary>
    public event EventHandler? SeriesColorOverridesChanged;

    private Color EffectiveColor(PlotSeries s)
        => !string.IsNullOrWhiteSpace(s.Name) && _seriesColorOverrides.TryGetValue(s.Name, out var c) ? c : s.Color;

    /// <summary>The user-picked color for a named series, or null when automatic.</summary>
    public Color? GetSeriesColorOverride(string name)
        => _seriesColorOverrides.TryGetValue(name, out var c) ? c : null;

    public void SetSeriesColorOverride(string name, Color color)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        _seriesColorOverrides[name] = color;
        UpdateLegend();
        Redraw();
        SeriesColorOverridesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSeriesColorOverride(string name)
    {
        if (_seriesColorOverrides.Remove(name))
        {
            UpdateLegend();
            Redraw();
            SeriesColorOverridesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Color picker for a named series (double-click its legend row, or a Plot Studio
    /// swatch). "Automatic" restores the host-assigned color.</summary>
    public void ShowSeriesColorEditor(string seriesName, FrameworkElement anchor)
    {
        if (string.IsNullOrWhiteSpace(seriesName)) return;

        var s = Series?.FirstOrDefault(x => x.Name == seriesName);
        var picker = new ColorPicker
        {
            IsAlphaEnabled = false,
            IsMoreButtonVisible = false,
            Color = s is null ? Colors.White : EffectiveColor(s),
            Width = 280,
        };
        var apply = new Button { Content = "Apply" };
        var auto = new Button { Content = "Automatic" };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(apply);
        buttons.Children.Add(auto);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(picker);
        panel.Children.Add(buttons);
        var fly = new Flyout { Content = panel };
        apply.Click += (_, _) =>
        {
            SetSeriesColorOverride(seriesName, picker.Color);
            fly.Hide();
        };
        auto.Click += (_, _) =>
        {
            ClearSeriesColorOverride(seriesName);
            fly.Hide();
        };
        fly.ShowAt(anchor);
    }

    private void UpdateLegend()
    {
        LegendStack.Children.Clear();
        _legendRowsByName.Clear();

        var entries = LegendEntries();
        bool visible = ShowLegend && entries.Count > 0;
        double k = _exportMode ? _exportScale : 1;
        bool across = LegendOptions.Horizontal;
        LegendStack.Orientation = across ? Orientation.Horizontal : Orientation.Vertical;
        LegendStack.Spacing = (across ? 24 : 4) * k;
        StyleLegendCard(visible);
        if (!visible) return;

        foreach (var s in entries) AddLegendRow(s, k);
    }

    /// <summary>Named series that belong in the legend ("/"-prefixed and editor-hidden names stay out, and in exports
    /// the curves hidden with a legend click).</summary>
    private List<PlotSeries> LegendEntries()
    {
        // One entry per name (the first series with it gives the swatch), as the legend editor lists them: hiding is by name,
        // so curves that share a name (e.g. every model curve of a Mueller matrix plot) share one entry that shows or hides
        // them all.
        var entries = new List<PlotSeries>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in Series ?? Enumerable.Empty<PlotSeries>())
        {
            if (string.IsNullOrWhiteSpace(s.Name) || s.Name.StartsWith("/", StringComparison.Ordinal)) continue;
            if (_exportMode && IsSeriesHidden(s)) continue;   // an exported figure has no use for a struck-through row
            if (!LegendOptions.HiddenNames.Contains(s.Name) && names.Add(s.Name)) entries.Add(s);
        }

        return entries;
    }

    // No fill and no outline unless the user chose colors, on screen and in exports alike: an opaque
    // card would hide whatever curve runs underneath the legend.
    private void StyleLegendCard(bool visible)
    {
        Color? outline = LegendOptions.OutlineColor;
        LegendBorder.Background = new SolidColorBrush(LegendOptions.BackgroundColor ?? Colors.Transparent);
        LegendBorder.BorderBrush = new SolidColorBrush(outline ?? Colors.Transparent);
        LegendBorder.BorderThickness = new Thickness(outline.HasValue ? 1 : 0);
        LegendBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddLegendRow(PlotSeries s, double k)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var ink = new SolidColorBrush(ExportSafe(EffectiveColor(s)));
        row.Children.Add(s.IsScatter ? MarkerSwatch(s, ink, k) : StrokeSwatch(s, ink, k));
        var caption = LegendCaption(s.Name);
        row.Children.Add(caption);

        // A hidden series keeps its entry, faded and struck through, so clicking it brings the curve back.
        bool hidden = IsSeriesHidden(s);
        if (hidden)
        {
            row.Opacity = 0.4;
            caption.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
        }

        if (!_exportMode) MakeLegendRowInteractive(row, s, hidden);
        LegendStack.Children.Add(row);
        _legendRowsByName[s.Name] = (row, caption);
    }

    private static Ellipse MarkerSwatch(PlotSeries s, Brush ink, double k) => new()
    {
        Width = 9 * k,
        Height = 9 * k,
        Margin = new Thickness(7 * k, 0, 8 * k, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Fill = s.IsOutline ? new SolidColorBrush(Colors.Transparent) : ink,
        Stroke = ink,
        StrokeThickness = s.IsOutline ? 2 * k : 0,
    };

    /// <summary>A short line in the series' own weight and dash style.</summary>
    private static Line StrokeSwatch(PlotSeries s, Brush ink, double k)
    {
        double weight = Math.Clamp(s.Thickness, 1.2, 4.5) * k;
        double length = 24 * k;
        double tall = Math.Max(4 * k, weight);
        var swatch = new Line
        {
            X1 = 0,
            X2 = length,
            Y1 = tall / 2,
            Y2 = tall / 2,
            Width = length,
            Height = tall,
            VerticalAlignment = VerticalAlignment.Center,
            Stroke = ink,
            StrokeThickness = weight,
        };
        if (LegendDashFor(s) is { } dashes) swatch.StrokeDashArray = dashes;
        return swatch;
    }

    private TextBlock LegendCaption(string name)
    {
        double size = LegendOptions.FontSize ?? 12;
        var caption = new TextBlock
        {
            Text = name,
            FontSize = _exportMode ? (size + 2) * _exportScale : size,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var chosenFont = ResolveFont(Appearance.FontFamilyName);
        if (_exportMode)
        {
            caption.FontFamily = chosenFont ?? ExportFont;
            caption.Foreground = new SolidColorBrush(Appearance.TextColor ?? Colors.Black);
        }
        else if (chosenFont is not null)
        {
            caption.FontFamily = chosenFont;
        }

        return caption;
    }

    /// <summary>
    /// A click shows / hides the curve at once. A double-click raises Tapped first, so the DoubleTapped handler
    /// flips the visibility back before opening the color editor: net effect, only the editor.
    /// </summary>
    private void MakeLegendRowInteractive(StackPanel row, PlotSeries s, bool hidden)
    {
        ToolTipService.SetToolTip(row, $"Click to {(hidden ? "show" : "hide")} '{s.Name}' · double-click to change its color");
        row.Tapped += (_, e) =>
        {
            e.Handled = true;
            ToggleLegendVisibility(s.Name);
        };
        row.DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            ToggleLegendVisibility(s.Name);
            ShowSeriesColorEditor(s.Name, row);
        };
    }

    /// <summary>Raised when a legend entry is single-clicked. A host may set
    /// <see cref="LegendItemToggledEventArgs.Handled"/> to take over visibility (e.g. Plot Studio
    /// unchecks its series row and rebuilds); otherwise the control hides/shows the series itself
    /// (tracked by name via <see cref="IsSeriesHidden(string)"/>) and redraws.</summary>
    public event EventHandler<LegendItemToggledEventArgs>? LegendItemToggled;

    // Legend rows by series name, so a visibility toggle can re-dim just the clicked row in place
    // (rebuilding the whole legend would destroy the row mid-click and swallow the double-click).
    private readonly Dictionary<string, (StackPanel Row, TextBlock Text)> _legendRowsByName = new();

    // Hidden series are tracked by NAME, not by the PlotSeries object — live plots push a brand-new
    // series list every frame (SetSeriesAndRedraw), so a per-object flag would reset each repopulate
    // and the curve would pop back on. Keyed by name, the hidden state survives (same approach as
    // the per-series color overrides).
    private readonly HashSet<string> _hiddenSeriesNames = new();

    private bool IsSeriesHidden(PlotSeries s) => !string.IsNullOrEmpty(s.Name) && _hiddenSeriesNames.Contains(s.Name);

    /// <summary>Whether a series (by name) is currently hidden from the plot.</summary>
    public bool IsSeriesHidden(string name) => !string.IsNullOrEmpty(name) && _hiddenSeriesNames.Contains(name);

    /// <summary>Show or hide a series by name (host-driven, e.g. to restore a saved view). Redraws.</summary>
    public void SetSeriesHidden(string name, bool hidden)
    {
        if (string.IsNullOrEmpty(name)) return;
        bool changed = hidden ? _hiddenSeriesNames.Add(name) : _hiddenSeriesNames.Remove(name);
        if (!changed) return;
        Redraw();
        UpdateLegend();
    }

    private void ToggleLegendVisibility(string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        bool currentlyHidden = _hiddenSeriesNames.Contains(name);

        var args = new LegendItemToggledEventArgs(name, !currentlyHidden);
        LegendItemToggled?.Invoke(this, args);
        if (args.Handled) return;   // a host owns this series' visibility (e.g. Plot Studio checkbox)

        if (currentlyHidden) _hiddenSeriesNames.Remove(name);
        else _hiddenSeriesNames.Add(name);

        // Redraw the plot NOW (the curve appears/disappears instantly) and re-dim just the clicked
        // row IN PLACE — no legend rebuild, so the row survives the click gesture (double-click for
        // the color editor still fires) and an open color flyout isn't torn out from under itself.
        Redraw();
        if (_legendRowsByName.TryGetValue(name, out var entry))
        {
            bool nowHidden = _hiddenSeriesNames.Contains(name);
            entry.Row.Opacity = nowHidden ? 0.4 : 1.0;
            entry.Text.TextDecorations = nowHidden
                ? Windows.UI.Text.TextDecorations.Strikethrough
                : Windows.UI.Text.TextDecorations.None;
        }
        else
        {
            UpdateLegend();   // row not mapped (shouldn't happen) — fall back to a full rebuild
        }
    }

    // ==================================================================
    // Pointer / zoom
    // ==================================================================
    private void PlotCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_hoverDwellActive) HideHover();   // pressing starts a drag / zoom / selection

        var press = e.GetCurrentPoint(PlotCanvas);
        var buttons = press.Properties;
        if (!buttons.IsLeftButtonPressed)
        {
            if (buttons.IsRightButtonPressed) _contextPos = press.Position;
            return;
        }

        PlotPointerPressed?.Invoke(this, e);
        if (e.Handled) return;

        double px = press.Position.X;
        int cursor = _cursorMode == 2 ? PairCursorNear(px) : 0;
        if (cursor != 0)
        {
            _dragCursor = cursor;   // a nearby pair cursor takes precedence over zooming
            PlotCanvas.CapturePointer(e.Pointer);
            return;
        }

        var frame = PlotArea(_hasSecondaryDrawn);
        double anchor = Pin(px, frame.Left, frame.Right);
        var mods = e.KeyModifiers;

        if (RangeSelectEnabled && mods.HasFlag(Windows.System.VirtualKeyModifiers.Control))
        {
            // Ctrl+click picks the point under the pointer: neither zoom nor a band.
            if (TryPixelXToDataX(px, out double picked)) PointSelected?.Invoke(this, (picked, true));
            e.Handled = true;
        }
        else if (StartsRangeSelection(mods))
        {
            _gesture.Selecting = true;
            _gesture.AnchorPx = anchor;
        }
        else
        {
            _gesture.Armed = true;
            _gesture.Active = false;
            _gesture.AnchorPx = anchor;
        }

        PlotCanvas.CapturePointer(e.Pointer);
    }

    /// <summary>1 or 2 when the press is within 6 px of that pair cursor (1 checked first), else 0.</summary>
    private int PairCursorNear(double px)
    {
        double c1 = CursorPx(_cursX1), c2 = CursorPx(_cursX2);
        if (double.IsFinite(c1) && Math.Abs(px - c1) <= 6) return 1;
        return double.IsFinite(c2) && Math.Abs(px - c2) <= 6 ? 2 : 0;
    }

    /// <summary>
    /// With RangeSelectModifier = None a plain drag selects (and nothing zooms); otherwise the drag must carry that
    /// modifier, leaving plain drags to zoom.
    /// </summary>
    private bool StartsRangeSelection(Windows.System.VirtualKeyModifiers mods)
    {
        if (!RangeSelectEnabled) return false;
        var needed = RangeSelectModifier;
        return needed == Windows.System.VirtualKeyModifiers.None
            ? mods == Windows.System.VirtualKeyModifiers.None
            : mods.HasFlag(needed);
    }

    /// <summary>Replaces the double-tap "zoom to extents" (e.g. a plot that toggles between two zoom levels).</summary>
    public Action? DoubleTapOverride { get; set; }

    /// <summary>False turns off the built-in dwell readout (for hosts that draw their own hover box).</summary>
    public bool HoverDwellEnabled { get; set; } = true;

    /// <summary>Raised on every pointer move over the plot with the data X under the pointer (NaN when it leaves).</summary>
    public event EventHandler<double>? PointerDataXChanged;

    private void PlotCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(PlotCanvas).Position;
        ReportPointerDataX(pos.X);

        if (_dragCursor > 0)
        {
            MoveDraggedCursor(pos.X);
            return;
        }

        if (!_gesture.Busy)
        {
            if (_cursorMode == 1) UpdateHoverReadout(pos);
            else if (_cursorMode == 0 && HoverDwellEnabled) HoverDwellMove(pos);
        }

        var frame = PlotArea(_hasSecondaryDrawn);
        double x = Pin(pos.X, frame.Left, frame.Right);

        if (_gesture.Selecting)
        {
            // The range band looks exactly like the zoom band.
            ShowRubberBand(frame);
            StretchRubberBand(_gesture.AnchorPx, x);
            return;
        }

        if (_gesture.Armed && !_gesture.Active)
        {
            if (Math.Abs(x - _gesture.AnchorPx) < 4) return;   // still a click, not a drag
            _gesture.Armed = false;
            _gesture.Active = true;
            ShowRubberBand(frame);
        }

        if (_gesture.Active) StretchRubberBand(_gesture.AnchorPx, x);
    }

    private void ReportPointerDataX(double px)
    {
        var listeners = PointerDataXChanged;
        if (listeners is null) return;
        var frame = PlotArea(_hasSecondaryDrawn);
        bool over = px >= frame.Left && px <= frame.Right;
        listeners.Invoke(this, over && TryPixelXToDataX(px, out double dataX) ? dataX : double.NaN);
    }

    private void MoveDraggedCursor(double px)
    {
        var frame = PlotArea(_hasSecondaryDrawn);
        if (!TryPixelXToDataX(Pin(px, frame.Left, frame.Right), out double dataX)) return;
        if (_dragCursor == 1) _cursX1 = dataX;
        else _cursX2 = dataX;
        UpdateCursorVisuals();
    }

    /// <summary>Puts the band on the canvas spanning the frame's height (its X extent is set separately).</summary>
    private void ShowRubberBand(FrameBox frame)
    {
        EnsureZoomRect();
        Canvas.SetTop(_rubberBand, frame.Top);
        _rubberBand.Height = frame.Height;
        _rubberBand.Visibility = Visibility.Visible;
    }

    private void StretchRubberBand(double anchorPx, double currentPx)
    {
        Canvas.SetLeft(_rubberBand, Math.Min(anchorPx, currentPx));
        _rubberBand.Width = Math.Abs(currentPx - anchorPx);
    }

    private void PlotCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragCursor > 0)
        {
            _dragCursor = 0;
            PlotCanvas.ReleasePointerCapture(e.Pointer);
        }
        else if (_gesture.Selecting)
        {
            _gesture.Selecting = false;
            PlotCanvas.ReleasePointerCapture(e.Pointer);
            _rubberBand.Visibility = Visibility.Collapsed;
            FinishRangeSelection(e.GetCurrentPoint(PlotCanvas).Position.X);
        }
        else if (_gesture.Armed)
        {
            _gesture.Armed = false;   // released without dragging
            PlotCanvas.ReleasePointerCapture(e.Pointer);
            _rubberBand.Visibility = Visibility.Collapsed;
        }
        else if (_gesture.Active)
        {
            _gesture.Active = false;
            PlotCanvas.ReleasePointerCapture(e.Pointer);
            _rubberBand.Visibility = Visibility.Collapsed;
            FinishZoomDrag(e.GetCurrentPoint(PlotCanvas).Position.X);
        }
    }

    /// <summary>The pointer was taken mid-gesture (a dialog opened, the input was cancelled): drop the gesture so no band
    /// or cursor drag is left following a pointer with no button down. A normal release has already cleared its flags,
    /// so the capture loss that its own ReleasePointerCapture raises changes nothing here.</summary>
    private void AbandonGesture()
    {
        if (!_gesture.Busy && _dragCursor == 0) return;
        _gesture = default;
        _dragCursor = 0;
        _rubberBand.Visibility = Visibility.Collapsed;
    }

    private void FinishRangeSelection(double releasePx)
    {
        var frame = PlotArea(_hasSecondaryDrawn);
        double end = Pin(releasePx, frame.Left, frame.Right);
        double start = _gesture.AnchorPx;
        if (!TryPixelXToDataX(Math.Min(start, end), out double d0) || !TryPixelXToDataX(Math.Max(start, end), out double d1))
            return;

        double lo = Math.Min(d0, d1), hi = Math.Max(d0, d1);
        // Under ~1 % of the visible span is a click, not a selection.
        var (shownLo, shownHi) = VisibleXRange;
        double shownSpan = double.IsFinite(shownLo) && double.IsFinite(shownHi) ? Math.Abs(shownHi - shownLo) : 0;
        if (!(shownSpan > 0) || hi - lo >= 0.01 * shownSpan) RangeSelected?.Invoke(this, (lo, hi));
    }

    private void FinishZoomDrag(double releasePx)
    {
        var frame = PlotArea(_hasSecondaryDrawn);
        double end = Pin(releasePx, frame.Left, frame.Right);
        double start = _gesture.AnchorPx;
        if (Math.Abs(end - start) < 10) return;   // too narrow to mean a zoom

        var (lo, hi) = GetCurrentVisibleXRange();
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || hi <= lo) return;

        double f0 = frame.FractionX(Math.Min(start, end));
        double f1 = frame.FractionX(Math.Max(start, end));
        _zoomX = new AxisSpan(Lerp(lo, hi, f0), Lerp(lo, hi, f1));
        Redraw();
        VisibleRangeChanged?.Invoke(this, EventArgs.Empty);
    }

    private static double Lerp(double from, double to, double t) => from + t * (to - from);

    // ---- Draggable legend ----------------------------------------------
    private void Legend_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (LegendBorder.Visibility != Visibility.Visible) return;
        _legendGrab = (e.GetCurrentPoint(this).Position, _legendOffset.X, _legendOffset.Y);
        LegendBorder.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Legend_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_legendGrab is not { } grab) return;

        var pointer = e.GetCurrentPoint(this).Position;

        // The legend may go anywhere on the control (title strip, margins, the outside strip) as long as it stays
        // entirely on it. Its untranslated spot is the canvas cell's top-right corner, 12 px in (its Margin).
        var canvasAt = PlotCanvas.TransformToVisual(this).TransformPoint(new Point(0, 0));
        double homeX = canvasAt.X + PlotCanvas.ActualWidth - 12 - LegendBorder.ActualWidth;
        double homeY = canvasAt.Y + 12;

        _legendSmartPlaced = false;   // the user's spot from now on
        _legendOffset.X = KeepLegendOnControl(grab.X + (pointer.X - grab.Pointer.X), homeX, ActualWidth, LegendBorder.ActualWidth);
        _legendOffset.Y = KeepLegendOnControl(grab.Y + (pointer.Y - grab.Pointer.Y), homeY, ActualHeight, LegendBorder.ActualHeight);
        e.Handled = true;
    }

    /// <summary>Limits a legend offset along one axis so the legend, untranslated at <paramref name="home"/>,
    /// stays within [0, <paramref name="extent"/>].</summary>
    private static double KeepLegendOnControl(double wanted, double home, double extent, double size)
        => Math.Clamp(wanted, -home, Math.Max(-home, extent - home - size));

    private void Legend_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_legendGrab is null) return;
        _legendGrab = null;
        LegendBorder.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    // ---- Legend placement for exports ------------------------------------

    /// <summary>True while the legend sits at its layout anchor (never dragged, or snapped back).</summary>
    private bool LegendAtAnchor => _legendOffset.X == 0 && _legendOffset.Y == 0;

    /// <summary>Set by <see cref="PlaceLegendClearOfData"/> when no spot is clear: the exported legend then gets a
    /// light backdrop so its text stays readable over the curves.</summary>
    private bool _legendBackdrop;

    private static readonly Color LegendBackdropColor = Color.FromArgb(217, 255, 255, 255);

    /// <summary>True while the on-screen legend sits where the smart legend put it (not dragged by the user): an export
    /// then places its own legend for the export's sizes instead of copying that spot.</summary>
    private bool _legendSmartPlaced;

    /// <summary>A filled polygon as columns about <paramref name="step"/> wide (its spans at each column's middle,
    /// inside the frame), so the legend placement weighs the area it covers and not only its outline.</summary>
    private static IEnumerable<LegendPlacement.Box> AreaColumns(PointCollection points, LegendPlacement.Box frame, double step)
    {
        double x0 = Math.Max(points.Min(p => p.X), frame.X), x1 = Math.Min(points.Max(p => p.X), frame.Right);
        var crossings = new List<double>();
        for (double left = x0; left < x1; left += step)
        {
            double width = Math.Min(step, x1 - left), xm = left + width / 2;
            crossings.Clear();
            for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
            {
                Point a = points[j], b = points[i];
                if ((a.X <= xm) != (b.X <= xm)) crossings.Add(a.Y + (xm - a.X) / (b.X - a.X) * (b.Y - a.Y));
            }

            crossings.Sort();
            for (int k = 0; k + 1 < crossings.Count; k += 2)   // even-odd: inside between each pair of crossings
            {
                double top = Math.Max(crossings[k], frame.Y), bottom = Math.Min(crossings[k + 1], frame.Bottom);
                if (bottom > top) yield return new LegendPlacement.Box(left, top, width, bottom - top);
            }
        }
    }

    /// <summary>
    /// Moves the legend to the spot INSIDE the plot frame that covers the least of the drawn data (see
    /// <see cref="LegendPlacement"/>): the curves, markers and in-plot labels (annotations, reference-line labels).
    /// When no spot is clear the legend gets a light backdrop. Called on export layouts after Redraw + UpdateLayout,
    /// only while the user has not dragged the legend and it is not parked outside. The on-screen legend never moves.
    /// </summary>
    private void PlaceLegendClearOfData(bool onScreen = false)
    {
        _legendBackdrop = false;
        if (LegendBorder.Visibility != Visibility.Visible || LegendOptions.OutsideRight || !LegendAtAnchor) return;

        // What the legend should not cover, in canvas coordinates.
        var r = PlotArea(_hasSecondaryDrawn);
        var frame = new LegendPlacement.Box(r.Left, r.Top, r.Width, r.Height);
        var lines = new List<((double X, double Y)[] Points, double Pad)>();
        var dots = new List<(double X, double Y, double Radius)>();
        var labels = new List<LegendPlacement.Box>();
        foreach (var child in PlotCanvas.Children)
        {
            switch (child)
            {
                case Polyline { Visibility: Visibility.Visible } pl when pl.Points.Count > 1:
                    lines.Add((pl.Points.Select(p => (p.X, p.Y)).ToArray(), pl.StrokeThickness / 2));
                    break;
                case Line { Visibility: Visibility.Visible, Tag: DataLineTag } dl:
                    lines.Add((new[] { (dl.X1, dl.Y1), (dl.X2, dl.Y2) }, dl.StrokeThickness / 2));
                    break;
                case Polygon { Visibility: Visibility.Visible } pg when pg.Points.Count > 2:
                    labels.AddRange(AreaColumns(pg.Points, frame, ES(6)));   // fills and bands cover their area
                    break;
                case Rectangle { Visibility: Visibility.Visible, Fill: SolidColorBrush { Color.A: > 0 } } shade:
                {
                    double x = Canvas.GetLeft(shade), y = Canvas.GetTop(shade);   // shaded X regions
                    if (double.IsFinite(x) && double.IsFinite(y) && shade.Width > 0 && shade.Height > 0)
                        labels.Add(new LegendPlacement.Box(x, y, shade.Width, shade.Height));
                    break;
                }
                case Microsoft.UI.Xaml.Shapes.Path { Tag: MarkerPathTag, Data: GeometryGroup g }:
                    foreach (var eg in g.Children.OfType<EllipseGeometry>()) dots.Add((eg.Center.X, eg.Center.Y, eg.RadiusX));
                    break;
                case TextBlock { Visibility: Visibility.Visible } tb when !string.IsNullOrEmpty(tb.Text):
                {
                    double x = Canvas.GetLeft(tb), y = Canvas.GetTop(tb);
                    var box = new LegendPlacement.Box(x, y, tb.ActualWidth, tb.ActualHeight);
                    // Tick labels sit outside the frame; these are in-plot labels.
                    if (double.IsFinite(x) && double.IsFinite(y) && box.Width > 0
                        && box.X > frame.X && box.Right < frame.Right && box.Y > frame.Y && box.Bottom < frame.Bottom)
                        labels.Add(box);
                    break;
                }
            }
        }

        double lw = LegendBorder.ActualWidth, lh = LegendBorder.ActualHeight;
        if (LegendPlacement.Best(frame, lw, lh, inset: ES(6), gap: ES(3), lines, dots, labels) is not { } best) return;
        _legendSmartPlaced = onScreen;

        // The legend's layout anchor: top-right of the canvas cell, inset by its margin.
        _legendOffset.X = best.X - (PlotCanvas.ActualWidth - LegendBorder.Margin.Right - lw);
        _legendOffset.Y = best.Y - LegendBorder.Margin.Top;

        if (best.Cover > 0 && LegendOptions.BackgroundColor is null)
        {
            _legendBackdrop = true;
            LegendBorder.Background = onScreen
                ? Application.Current.Resources["SolidBackgroundFillColorBaseBrush"] as Brush ?? new SolidColorBrush(LegendBackdropColor)
                : new SolidColorBrush(LegendBackdropColor);
        }
    }

    /// <summary>
    /// On-screen smart legend: once laid out (and after every resize) the legend moves to the spot inside the frame
    /// that covers the least data, with a theme backdrop when no spot is clear. For fixed displays such as the model
    /// report; a legend the user drags is left where it is until the next resize.
    /// </summary>
    public void EnableSmartLegend()
    {
        void Place()
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _legendSmartPlaced = false;
                _legendOffset.X = 0;
                _legendOffset.Y = 0;
                UpdateLayout();
                PlaceLegendClearOfData(onScreen: true);
            });
        }

        SizeChanged += (_, _) => Place();
        Loaded += (_, _) => Place();
    }

    private async void PlotCanvas_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var at = e.GetPosition(PlotCanvas);
        int axis = AxisValueBandAt(at, PlotArea(_hasSecondaryDrawn), _hasSecondaryDrawn);
        if (axis >= 0)
        {
            // Right-clicking an axis's tick values opens that axis's scale settings.
            e.Handled = true;
            await ShowCustomScaleDialogAsync(axis);
        }
        else if (PlotCanvas.ContextFlyout is MenuFlyout menu)
        {
            menu.ShowAt(PlotCanvas, at);
        }
    }

    /// <summary>Which axis's value strip holds <paramref name="p"/>: 1 left, 2 right (only when drawn), 0 below the
    /// frame; -1 anywhere else.</summary>
    private static int AxisValueBandAt(Point p, FrameBox frame, bool rightAxisDrawn)
    {
        bool level = p.Y >= frame.Top && p.Y <= frame.Bottom;
        if (level && p.X < frame.Left) return 1;
        if (level && rightAxisDrawn && p.X > frame.Right) return 2;
        if (p.Y > frame.Bottom && p.X >= frame.Left && p.X <= frame.Right) return 0;
        return -1;
    }

    // ==================================================================
    // Custom axis titles (double-click a title) and custom scale
    // (right-click an axis band or title / context menu "Custom Scale").
    // ==================================================================

    private void AxisTitle_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is TextBlock tb) ShowAxisTitleEditor(tb);
    }

    private async void AxisTitle_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not TextBlock tb) return;
        e.Handled = true;
        await ShowCustomScaleDialogAsync(AxisOf(tb));
    }

    private int AxisOf(TextBlock tb) =>
        ReferenceEquals(tb, XTitleText) ? 0
        : ReferenceEquals(tb, PrimaryYTitleText) ? 1
        : ReferenceEquals(tb, SecondaryYTitleText) ? 2
        : 3;   // TitleText (the plot title)

    private void ShowAxisTitleEditor(TextBlock anchor)
    {
        int axis = AxisOf(anchor);
        var box = new TextBox
        {
            Text = anchor.Text,
            MinWidth = 240,
            PlaceholderText = "blank = automatic",
        };
        var apply = new Button { Content = "Apply" };
        var auto = new Button { Content = "Automatic" };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(apply);
        buttons.Children.Add(auto);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var fly = new Flyout { Content = panel };

        void Commit(string? text)
        {
            SetCustomAxisTitle(axis, string.IsNullOrWhiteSpace(text) ? null : text!.Trim());
            fly.Hide();
        }

        apply.Click += (_, _) => Commit(box.Text);
        auto.Click += (_, _) => Commit(null);
        box.KeyDown += (_, ke) =>
        {
            if (ke.Key == Windows.System.VirtualKey.Enter) Commit(box.Text);
        };
        fly.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
        fly.ShowAt(anchor);
    }

    /// <summary>Overrides a title (0 = X, 1 = primary Y, 2 = secondary Y, 3 = plot title);
    /// null restores the automatic title.</summary>
    public void SetCustomAxisTitle(int axis, string? title)
    {
        switch (axis)
        {
            case 0:
                if (_energyX) _customEnergyXTitle = title;
                else _customXTitle = title;
                UpdateXTitleForMode();
                break;
            case 1:
                _customY1Title = title;
                if (title is not null) PrimaryYAxisTitle = title;
                else UpdateAxesFromSeries();
                break;
            case 2:
                _customY2Title = title;
                if (title is not null) SecondaryYAxisTitle = title;
                else UpdateAxesFromSeries();
                break;
            default:
                _customDataTitle = title;
                DataTitle = title ?? _autoDataTitle;
                break;
        }
    }

    /// <summary>Excel-style Axis Options: Scale (min/max per axis, blank = automatic, in the
    /// axis's DISPLAYED units), Text (font / sizes / color for titles and tick values), and
    /// Gridlines. <paramref name="focusAxis"/> (0 = X, 1 = primary Y, 2 = secondary Y)
    /// preselects that axis's minimum box.</summary>
    private async Task ShowCustomScaleDialogAsync(int focusAxis = -1)
    {
        if (XamlRoot is null) return;

        // The X boxes speak the DISPLAYED units: eV when the photon-energy axis is on
        // (the transformed zoom values already are eV), the real values otherwise.
        double XDisp(double v) => _energyX ? v : InvX(v);
        double XStore(double v) => _energyX ? v : TX(v);

        // ---- Scale tab ----------------------------------------------
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        void Put(FrameworkElement el, int r2, int c)
        {
            Grid.SetRow(el, r2);
            Grid.SetColumn(el, c);
            grid.Children.Add(el);
        }
        void AddRowDef() => grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        TextBlock Header(string t) => new() { Text = t, Opacity = 0.7 };
        TextBlock AxisLabel(string t, string fallback) => new()
        {
            Text = string.IsNullOrWhiteSpace(t) ? fallback : t,
            VerticalAlignment = VerticalAlignment.Center,
        };
        TextBox Box(double value, double drawn) => new()
        {
            Text = double.IsFinite(value) ? value.ToString("G6", CultureInfo.CurrentCulture) : string.Empty,
            PlaceholderText = double.IsFinite(drawn) ? $"auto ({drawn:0.###})" : "auto",
            MinWidth = 110,
        };

        int row = 0;
        AddRowDef();
        Put(Header("Minimum"), row, 1);
        Put(Header("Maximum"), row, 2);
        Put(Header("Increment"), row, 3);
        row++;

        AddRowDef();
        var xMinBox = Box(XDisp(_zoomX.Lo), XDisp(_shownX.Lo));
        var xMaxBox = Box(XDisp(_zoomX.Hi), XDisp(_shownX.Hi));
        var xIncBox = Box(XTickIncrement, double.NaN);
        Put(AxisLabel(XAxisTitle, "X"), row, 0);
        Put(xMinBox, row, 1);
        Put(xMaxBox, row, 2);
        Put(xIncBox, row, 3);
        row++;

        AddRowDef();
        var y1MinBox = Box(PrimaryYAxisMinOverride, InvY1(_shownY1.Lo));
        var y1MaxBox = Box(PrimaryYAxisMaxOverride, InvY1(_shownY1.Hi));
        var y1IncBox = Box(Y1TickIncrement, double.NaN);
        Put(AxisLabel(PrimaryYAxisTitle, "Y (left)"), row, 0);
        Put(y1MinBox, row, 1);
        Put(y1MaxBox, row, 2);
        Put(y1IncBox, row, 3);
        row++;

        TextBox? y2MinBox = null, y2MaxBox = null, y2IncBox = null;
        if (_hasSecondaryDrawn)
        {
            AddRowDef();
            y2MinBox = Box(SecondaryYAxisMinOverride, InvY2(_shownY2.Lo));
            y2MaxBox = Box(SecondaryYAxisMaxOverride, InvY2(_shownY2.Hi));
            y2IncBox = Box(Y2TickIncrement, double.NaN);
            ToolTipService.SetToolTip(y2IncBox,
                "Automatic right-axis labels align with the left axis's gridlines; a manual increment gives the right axis its own tick positions.");
            Put(AxisLabel(SecondaryYAxisTitle, "Y (right)"), row, 0);
            Put(y2MinBox, row, 1);
            Put(y2MaxBox, row, 2);
            Put(y2IncBox, row, 3);
        }

        // ---- Text tab -----------------------------------------------
        string[] fontChoices =
        {
            "(theme default)", "FilmSense Light", "FilmSense Light Wide", "FilmSense Display",
            "Google Sans", "Segoe UI", "Arial", "Times New Roman", "Consolas",
        };
        var titleSizeBox = new NumberBox
        {
            Header = "Axis title size",
            Value = Appearance.TitleSize ?? 13,
            Minimum = 8,
            Maximum = 40,
            SmallChange = 1,
            Width = 132,
        };
        var plotTitleSizeBox = new NumberBox
        {
            Header = "Plot title size",
            Value = Appearance.PlotTitleSize ?? (Appearance.TitleSize ?? 13) + 2,
            Minimum = 8,
            Maximum = 44,
            SmallChange = 1,
            Width = 132,
        };
        var tickSizeBox = new NumberBox
        {
            Header = "Value size",
            Value = Appearance.TickSize ?? 12,
            Minimum = 6,
            Maximum = 32,
            SmallChange = 1,
            Width = 132,
        };
        var fontBox = new ComboBox { Header = "Font", MinWidth = 220, ItemsSource = fontChoices };
        int fontIx = Appearance.FontFamilyName is null ? 0 : Array.IndexOf(fontChoices, Appearance.FontFamilyName);
        fontBox.SelectedIndex = fontIx >= 0 ? fontIx : 0;
        var (textColorBtn, getTextColor) = MakeColorPick(Appearance.TextColor);

        var sizesRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        sizesRow.Children.Add(titleSizeBox);
        sizesRow.Children.Add(plotTitleSizeBox);
        sizesRow.Children.Add(tickSizeBox);
        var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        colorRow.Children.Add(new TextBlock { Text = "Text color", VerticalAlignment = VerticalAlignment.Center });
        colorRow.Children.Add(textColorBtn);
        var textPanel = new StackPanel { Spacing = 10 };
        textPanel.Children.Add(sizesRow);
        textPanel.Children.Add(fontBox);
        textPanel.Children.Add(colorRow);

        // ---- Gridlines tab ------------------------------------------
        var gridVisibleBox = new CheckBox { Content = "Show gridlines", IsChecked = Appearance.GridVisible };
        var gridOpacity = new Slider
        {
            Header = "Opacity (%)",
            Minimum = 5,
            Maximum = 100,
            StepFrequency = 5,
            Value = Math.Clamp(Appearance.GridOpacity, 0.05, 1) * 100,
            MinWidth = 220,
        };
        var (gridColorBtn, getGridColor) = MakeColorPick(Appearance.GridColor);
        var gridColorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        gridColorRow.Children.Add(new TextBlock { Text = "Gridline color", VerticalAlignment = VerticalAlignment.Center });
        gridColorRow.Children.Add(gridColorBtn);

        var (axisColorBtn, getAxisColor) = MakeColorPick(Appearance.AxisColor);
        var axisColorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        axisColorRow.Children.Add(new TextBlock { Text = "Plot lines color", VerticalAlignment = VerticalAlignment.Center });
        axisColorRow.Children.Add(axisColorBtn);
        ToolTipService.SetToolTip(axisColorRow, "The frame outline, tick marks, and cursor lines — one color, changed together.");

        var gridPanel = new StackPanel { Spacing = 10 };
        gridPanel.Children.Add(gridVisibleBox);
        gridPanel.Children.Add(gridOpacity);
        gridPanel.Children.Add(gridColorRow);
        gridPanel.Children.Add(axisColorRow);

        // ---- Ticks tab (major at the increment, minor halfway) -------
        var ticksGrid = new Grid { ColumnSpacing = 16, RowSpacing = 8 };
        ticksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ticksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ticksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void PutTick(FrameworkElement el, int r3, int c3)
        {
            Grid.SetRow(el, r3);
            Grid.SetColumn(el, c3);
            ticksGrid.Children.Add(el);
        }
        CheckBox TickCb(bool isChecked) => new()
        {
            IsChecked = isChecked,
            MinWidth = 32,
            Padding = new Thickness(0),
        };

        ticksGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        PutTick(new TextBlock { Text = "Major", Opacity = 0.7 }, 0, 1);
        PutTick(new TextBlock { Text = "Minor", Opacity = 0.7 }, 0, 2);

        ticksGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var xMajCb = TickCb(Appearance.XMajorTicks);
        var xMinCb = TickCb(Appearance.XMinorTicks);
        PutTick(new TextBlock { Text = "X", VerticalAlignment = VerticalAlignment.Center }, 1, 0);
        PutTick(xMajCb, 1, 1);
        PutTick(xMinCb, 1, 2);

        ticksGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var y1MajCb = TickCb(Appearance.Y1MajorTicks);
        var y1MinCb = TickCb(Appearance.Y1MinorTicks);
        PutTick(new TextBlock { Text = "Y (left)", VerticalAlignment = VerticalAlignment.Center }, 2, 0);
        PutTick(y1MajCb, 2, 1);
        PutTick(y1MinCb, 2, 2);

        CheckBox? y2MajCb = null, y2MinCb = null;
        if (_hasSecondaryDrawn)
        {
            ticksGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            y2MajCb = TickCb(Appearance.Y2MajorTicks);
            y2MinCb = TickCb(Appearance.Y2MinorTicks);
            PutTick(new TextBlock { Text = "Y (right)", VerticalAlignment = VerticalAlignment.Center }, 3, 0);
            PutTick(y2MajCb, 3, 1);
            PutTick(y2MinCb, 3, 2);
        }

        var pivot = new Pivot { MinWidth = 400 };
        pivot.Items.Add(new PivotItem { Header = "Scale", Content = grid });
        pivot.Items.Add(new PivotItem { Header = "Text", Content = textPanel });
        pivot.Items.Add(new PivotItem { Header = "Ticks", Content = ticksGrid });
        pivot.Items.Add(new PivotItem { Header = "Lines", Content = gridPanel });

        var dialog = new ContentDialog
        {
            Title = "Axis Options",
            Content = pivot,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var focusBox = focusAxis switch { 0 => xMinBox, 1 => y1MinBox, 2 => y2MinBox, _ => null };
        if (focusBox is not null)
            dialog.Opened += (_, _) => focusBox.Focus(FocusState.Programmatic);

        // Only the boxes the user changed are applied. The others keep their exact values (a host's sticky scale, the
        // replay pin, a drag zoom: the boxes show them rounded), and only an edited axis becomes a user-fixed scale.
        var shown = new Dictionary<TextBox, string>();
        foreach (var b in new[] { xMinBox, xMaxBox, xIncBox, y1MinBox, y1MaxBox, y1IncBox, y2MinBox, y2MaxBox, y2IncBox })
            if (b is not null) shown[b] = b.Text;
        bool Edited(TextBox? box) => box is not null && box.Text != shown[box];
        double Value(TextBox box, double before) => Edited(box) ? Parse(box.Text) : before;

        if (await ShowEditorAsync(dialog) != ContentDialogResult.Primary) return;

        static double Parse(string text)
        {
            text = text.Trim();
            if (text.Length == 0) return double.NaN;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double v)) return v;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
        }

        if (Edited(xMinBox) || Edited(xMaxBox))
        {
            double xmin = Edited(xMinBox) ? XStore(Parse(xMinBox.Text)) : _zoomX.Lo;
            double xmax = Edited(xMaxBox) ? XStore(Parse(xMaxBox.Text)) : _zoomX.Hi;
            if (double.IsFinite(xmin) && double.IsFinite(xmax) && xmax > xmin)
            {
                _zoomX.Lo = xmin;
                _zoomX.Hi = xmax;
                UserXScaleActive = true;    // MANUAL scale: holds until the boxes are cleared to auto
            }
            else
            {
                _zoomX.Lo = double.NaN;
                _zoomX.Hi = double.NaN;
                UserXScaleActive = false;
            }
        }

        // A pair typed high-to-low means that range, not an upside-down axis.
        static (double Min, double Max) Ascending(double a, double b) => a > b ? (b, a) : (a, b);

        if (Edited(y1MinBox) || Edited(y1MaxBox))
        {
            (PrimaryYAxisMinOverride, PrimaryYAxisMaxOverride) = Ascending(
                Value(y1MinBox, PrimaryYAxisMinOverride), Value(y1MaxBox, PrimaryYAxisMaxOverride));
            UserPrimaryYScaleActive = double.IsFinite(PrimaryYAxisMinOverride) || double.IsFinite(PrimaryYAxisMaxOverride);
        }

        if (y2MinBox is not null && y2MaxBox is not null && (Edited(y2MinBox) || Edited(y2MaxBox)))
            (SecondaryYAxisMinOverride, SecondaryYAxisMaxOverride) = Ascending(
                Value(y2MinBox, SecondaryYAxisMinOverride), Value(y2MaxBox, SecondaryYAxisMaxOverride));

        double xInc = Value(xIncBox, XTickIncrement);
        XTickIncrement = xInc > 0 ? xInc : double.NaN;
        double y1Inc = Value(y1IncBox, Y1TickIncrement);
        Y1TickIncrement = y1Inc > 0 ? y1Inc : double.NaN;
        if (y2IncBox is not null)
        {
            double y2Inc = Value(y2IncBox, Y2TickIncrement);
            Y2TickIncrement = y2Inc > 0 ? y2Inc : double.NaN;
        }

        Appearance.TitleSize = double.IsFinite(titleSizeBox.Value) ? titleSizeBox.Value : null;
        Appearance.PlotTitleSize = double.IsFinite(plotTitleSizeBox.Value) ? plotTitleSizeBox.Value : null;
        Appearance.TickSize = double.IsFinite(tickSizeBox.Value) ? tickSizeBox.Value : null;
        Appearance.FontFamilyName = fontBox.SelectedIndex <= 0 ? null : fontChoices[fontBox.SelectedIndex];
        Appearance.TextColor = getTextColor();
        Appearance.GridVisible = gridVisibleBox.IsChecked == true;
        Appearance.GridOpacity = gridOpacity.Value / 100.0;
        Appearance.GridColor = getGridColor();
        Appearance.AxisColor = getAxisColor();
        Appearance.XMajorTicks = xMajCb.IsChecked == true;
        Appearance.XMinorTicks = xMinCb.IsChecked == true;
        Appearance.Y1MajorTicks = y1MajCb.IsChecked == true;
        Appearance.Y1MinorTicks = y1MinCb.IsChecked == true;
        if (y2MajCb is not null) Appearance.Y2MajorTicks = y2MajCb.IsChecked == true;
        if (y2MinCb is not null) Appearance.Y2MinorTicks = y2MinCb.IsChecked == true;

        ApplyAppearance();   // includes the Redraw
        VisibleRangeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Shows one of the plot's editors. A window shows only one ContentDialog at a time, so on a plot that sits inside
    /// one (the oscillator editor, Model Validation) the same content opens in a flyout on the plot instead.
    /// </summary>
    private async Task<ContentDialogResult> ShowEditorAsync(ContentDialog dialog)
    {
        if (!VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is ContentDialog))
            return await dialog.ShowAsync();

        var content = dialog.Content as UIElement;
        dialog.Content = null;   // the flyout takes it over
        var apply = new Button { Content = dialog.PrimaryButtonText };
        var cancel = new Button { Content = dialog.CloseButtonText };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = dialog.Title as string ?? string.Empty, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        if (content is not null) panel.Children.Add(content);
        panel.Children.Add(buttons);

        var fly = new Flyout
        {
            Content = panel,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Auto,
            FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter)) { Setters = { new Setter(FrameworkElement.MaxWidthProperty, 900.0) } },
        };
        var result = ContentDialogResult.None;
        var closed = new TaskCompletionSource();
        apply.Click += (_, _) =>
        {
            result = ContentDialogResult.Primary;
            fly.Hide();
        };
        cancel.Click += (_, _) => fly.Hide();
        fly.Closed += (_, _) => closed.TrySetResult();
        fly.ShowAt(this);
        await closed.Task;
        return result;
    }

    /// <summary>Legend editor: font size, layout direction, and which series appear (a series
    /// name starting with "/" is always hidden).</summary>
    public async Task ShowLegendEditorAsync()
    {
        if (XamlRoot is null) return;

        var sizeBox = new NumberBox
        {
            Header = "Font size",
            Value = LegendOptions.FontSize ?? 12,
            Minimum = 8,
            Maximum = 28,
            SmallChange = 1,
            Width = 140,
        };
        var layoutBox = new ComboBox
        {
            Header = "Layout",
            ItemsSource = new[] { "Vertical (column)", "Horizontal (row)" },
            SelectedIndex = LegendOptions.Horizontal ? 1 : 0,
            MinWidth = 170,
        };
        var positionBox = new ComboBox
        {
            Header = "Position",
            ItemsSource = new[] { "Inside the plot (floating)", "Right of the plot (outside)" },
            SelectedIndex = LegendOptions.OutsideRight ? 1 : 0,
            MinWidth = 200,
        };
        ToolTipService.SetToolTip(positionBox, "Outside: the plot frame shrinks to reserve a strip on the right and the legend sits there. Either way the legend stays draggable.");
        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        topRow.Children.Add(sizeBox);
        topRow.Children.Add(layoutBox);
        topRow.Children.Add(positionBox);

        var (bgBtn, getBg) = MakeColorPick(LegendOptions.BackgroundColor);
        var (outlineBtn, getOutline) = MakeColorPick(LegendOptions.OutlineColor);
        var colorsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        colorsRow.Children.Add(new TextBlock { Text = "Background", VerticalAlignment = VerticalAlignment.Center });
        colorsRow.Children.Add(bgBtn);
        colorsRow.Children.Add(new TextBlock { Text = "Outline", Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        colorsRow.Children.Add(outlineBtn);
        ToolTipService.SetToolTip(colorsRow, "Defaults: background blends with the plot (white in exports); no outline.");

        var entriesPanel = new StackPanel { Spacing = 4 };
        var checks = new List<(string Name, CheckBox Box)>();
        foreach (var s in Series ?? Enumerable.Empty<PlotSeries>())
        {
            if (string.IsNullOrWhiteSpace(s.Name) || s.Name.StartsWith("/", StringComparison.Ordinal)) continue;
            if (checks.Any(c => c.Name == s.Name)) continue;
            var cb = new CheckBox
            {
                Content = s.Name,
                IsChecked = !LegendOptions.HiddenNames.Contains(s.Name),
                MinWidth = 0,
            };
            checks.Add((s.Name, cb));
            entriesPanel.Children.Add(cb);
        }

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(topRow);
        panel.Children.Add(colorsRow);
        panel.Children.Add(new TextBlock { Text = "Show in legend", Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(new ScrollViewer { Content = entriesPanel, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        panel.Children.Add(new TextBlock
        {
            Text = "Tip: renaming a series to start with \"/\" always hides it from the legend.",
            Opacity = 0.55,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        });

        var dialog = new ContentDialog
        {
            Title = "Legend",
            Content = panel,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await ShowEditorAsync(dialog) != ContentDialogResult.Primary) return;

        LegendOptions.FontSize = double.IsFinite(sizeBox.Value) ? sizeBox.Value : null;
        LegendOptions.Horizontal = layoutBox.SelectedIndex == 1;
        bool outside = positionBox.SelectedIndex == 1;
        bool positionChanged = outside != LegendOptions.OutsideRight;
        LegendOptions.OutsideRight = outside;
        LegendOptions.BackgroundColor = getBg();
        LegendOptions.OutlineColor = getOutline();
        foreach (var (name, cb) in checks)
        {
            if (cb.IsChecked == true) LegendOptions.HiddenNames.Remove(name);
            else LegendOptions.HiddenNames.Add(name);
        }

        UpdateLegend();
        if (positionChanged)
        {
            // Snap back to the layout anchor so the legend lands in (or leaves) the reserved
            // strip, then redraw: the frame geometry changes with the reserve.
            _legendOffset.X = 0;
            _legendOffset.Y = 0;
        }

        Redraw();
    }

    /// <summary>A compact color chooser: a swatch button opening a ColorPicker flyout with a
    /// "Theme default" reset; the returned getter yields null for default.</summary>
    private (Button Btn, Func<Color?> Get) MakeColorPick(Color? current)
    {
        Color? chosen = current;
        var swatch = new Rectangle
        {
            Width = 28,
            Height = 14,
            RadiusX = 2,
            RadiusY = 2,
            Fill = new SolidColorBrush(chosen ?? Colors.Gray),
            Opacity = chosen is null ? 0.35 : 1,
        };
        var btn = new Button { Content = swatch, Padding = new Thickness(8, 5, 8, 5) };

        var picker = new ColorPicker
        {
            IsAlphaEnabled = false,
            IsMoreButtonVisible = false,
            Width = 280,
            Color = chosen ?? Colors.White,
        };
        var apply = new Button { Content = "Apply" };
        var reset = new Button { Content = "Theme default" };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(apply);
        buttons.Children.Add(reset);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(picker);
        panel.Children.Add(buttons);
        var fly = new Flyout { Content = panel };
        apply.Click += (_, _) =>
        {
            chosen = picker.Color;
            swatch.Fill = new SolidColorBrush(picker.Color);
            swatch.Opacity = 1;
            fly.Hide();
        };
        reset.Click += (_, _) =>
        {
            chosen = null;
            swatch.Opacity = 0.35;
            fly.Hide();
        };
        btn.Flyout = fly;
        return (btn, () => chosen);
    }

    /// <summary>
    /// Raised each time the context menu opens, after its standard items are rebuilt, so hosts can append their own
    /// items (anything added to the menu outside this event is cleared on the next open).
    /// </summary>
    public event EventHandler<PlotContextMenuEventArgs>? ContextMenuOpening;

    // Where the right button went down (canvas coordinates): the point the context menu is about.
    private Point? _contextPos;

    private void BuildContextMenu()
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => OnContextMenuOpening(menu);
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            ScheduleResume(150);
        };
        PlotCanvas.ContextFlyout = menu;
    }

    private void OnContextMenuOpening(MenuFlyout menu)
    {
        // The plot stays frozen while the menu is up, and no pending resume may fire meanwhile.
        _menuOpen = true;
        SuspendRedraw();
        PopulateContextMenu(menu);

        double dataX = double.NaN, dataY = double.NaN;
        if (_contextPos is { } clicked && TryGetDataAt(clicked, out double cx, out double cy)) (dataX, dataY) = (cx, cy);
        _contextPos = null;
        ContextMenuOpening?.Invoke(this, new PlotContextMenuEventArgs(menu, dataX, dataY));
    }

    // ---- live-feed suspension (keep right-click / copy usable on live plots) ----------
    //
    // On a rapidly-updating plot the incoming SetSeriesAndRedraw feed clears and rebuilds the
    // canvas every frame, which disrupts the right-tap gesture BEFORE the menu can even open (the
    // pointer down→up straddles a rebuild). So we freeze the FEED from the moment the pointer is
    // pressed until shortly after the interaction ends — only SetSeriesAndRedraw is gated, so
    // interactive redraws (drag-zoom, cursors, the menu itself) keep working normally.
    private bool _redrawSuspended;
    private bool _menuOpen;
    private bool _hasPendingSeries;
    private IEnumerable<PlotSeries>? _pendingSeries;
    private string _pendingXTitle = string.Empty;
    private string _pendingDataTitle = string.Empty;
    private DispatcherTimer? _resumeTimer;

    /// <summary>Freeze the live feed: incoming <see cref="SetSeriesAndRedraw"/> updates are stashed,
    /// not drawn, so the right-click gesture completes and Copy Data reflects the frozen view.</summary>
    private void SuspendRedraw()
    {
        _redrawSuspended = true;
        _resumeTimer?.Stop();
    }

    /// <summary>Resume the feed after <paramref name="ms"/> of no interaction (coalesces the
    /// pointer-release / menu-close / pointer-exit events into one resume).</summary>
    private void ScheduleResume(int ms)
    {
        if (_resumeTimer is null)
        {
            _resumeTimer = new DispatcherTimer();
            _resumeTimer.Tick += (_, _) =>
            {
                _resumeTimer!.Stop();
                if (_menuOpen) return;   // still interacting — stay frozen
                ResumeRedraw();
            };
        }

        _resumeTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _resumeTimer.Stop();
        _resumeTimer.Start();
    }

    /// <summary>Unfreeze and apply the most recent stashed update (if any).</summary>
    private void ResumeRedraw()
    {
        if (!_redrawSuspended) return;
        _redrawSuspended = false;
        if (!_hasPendingSeries) return;
        _hasPendingSeries = false;
        var series = _pendingSeries ?? Enumerable.Empty<PlotSeries>();
        _pendingSeries = null;
        SetSeriesAndRedraw(series, _pendingXTitle, _pendingDataTitle);
    }

    /// <summary>Rebuilt on every open so toggle states and axis-dependent items stay current.</summary>
    private void PopulateContextMenu(MenuFlyout menu)
    {
        var items = menu.Items;
        items.Clear();

        items.Add(MenuCommand("Zoom Extents", ZoomExtents));
        items.Add(MenuCommand("Axis Options...", () => ShowCustomScaleDialogAsync()));
        items.Add(Submenu("Axes", AxisMenuItems()));
        items.Add(Submenu("Cursors", CursorMenuItems()));
        items.Add(Submenu("Annotations", AnnotationMenuItems()));
        if (ShowLegend) items.Add(MenuCommand("Legend...", ShowLegendEditorAsync));

        items.Add(new MenuFlyoutSeparator());
        items.Add(MenuCommand("Copy Image", CopyImageAsync));
        items.Add(MenuCommand("Save Image As... (PNG / SVG)", SaveImageAsync));
        items.Add(MenuCommand("Copy Data", CopyData));

        items.Add(new MenuFlyoutSeparator());
        items.Add(PlotStudioMenuItem());
    }

    private static MenuFlyoutItem MenuCommand(string text, Action run)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => run();
        return item;
    }

    private static MenuFlyoutItem MenuCommand(string text, Func<Task> runAsync)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += async (_, _) => await runAsync();
        return item;
    }

    private static MenuFlyoutSubItem Submenu(string text, IEnumerable<MenuFlyoutItemBase> children)
    {
        var sub = new MenuFlyoutSubItem { Text = text };
        foreach (var child in children) sub.Items.Add(child);
        return sub;
    }

    private static ToggleMenuFlyoutItem MenuToggle(string text, bool on, Action<bool> apply)
    {
        var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = on };
        item.Click += (_, _) => apply(item.IsChecked);
        return item;
    }

    private IEnumerable<MenuFlyoutItemBase> AxisMenuItems()
    {
        yield return MenuToggle("Log X axis", LogX, on => LogX = on);
        yield return MenuToggle("Log Y axis", LogYPrimary, on => LogYPrimary = on);
        if (_hasSecondaryDrawn) yield return MenuToggle("Log right Y axis", LogYSecondary, on => LogYSecondary = on);

        // The eV axis is offered for wavelength plots in nm only (its transform takes nm: not a µm axis, nor other nm axes
        // such as thickness), or to switch it back off.
        if (ShowEnergyScale || (_autoXTitle is { } xTitle && xTitle.StartsWith("Wavelength", StringComparison.OrdinalIgnoreCase)
                && xTitle.Contains("nm", StringComparison.Ordinal)))
            yield return MenuToggle("Photon energy X axis (eV)", ShowEnergyScale, on => ShowEnergyScale = on);
    }

    private IEnumerable<MenuFlyoutItemBase> CursorMenuItems()
    {
        string[] names = { "Off", "Hover readout", "Cursor pair (Δ readout)" };
        for (int mode = 0; mode < names.Length; mode++)
        {
            int chosen = mode;
            var item = new RadioMenuFlyoutItem { Text = names[mode], GroupName = "plotCursors", IsChecked = _cursorMode == mode };
            item.Click += (_, _) => CursorMode = chosen;
            yield return item;
        }
    }

    private IEnumerable<MenuFlyoutItemBase> AnnotationMenuItems()
    {
        yield return MenuCommand("Add text...", AddTextAnnotationAsync);
        yield return MenuCommand("Add shaded region...", AddShadedRegionAsync);
        if (TextAnnotations.Count == 0 && ShadedRegions.Count == 0 && PointAnnotations.Count == 0) yield break;

        yield return new MenuFlyoutSeparator();
        yield return MenuCommand("Clear annotations", () =>
        {
            TextAnnotations.Clear();
            ShadedRegions.Clear();
            PointAnnotations.Clear();
            Redraw();
        });
    }

    private MenuFlyoutItem PlotStudioMenuItem()
    {
        var item = MenuCommand("Add to Plot Studio", () =>
        {
            // A plain click adds quietly so work continues here; Shift+click also switches to the studio.
            bool shiftDown = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            ViewModels.PlotStudioState.AddPlot(this, open: shiftDown);
        });
        ToolTipService.SetToolTip(item, "Adds this plot's curves to the Plot Studio workspace. Hold Shift while clicking to also open Plot Studio.");
        return item;
    }

    /// <summary>
    /// Copies the drawn series as tab-delimited text. Series on the same X values share one X column (in the axis's
    /// displayed units, so eV when that axis is on), followed by their Y columns; curves on other X values (a model's
    /// fine grid beside the measured LEDs) get their own X column. A plot of single points (a trajectory) gives one
    /// row per point. Series hidden with a legend click are left out. On a name axis the X column holds the names.
    /// </summary>
    public void CopyData()
    {
        var series = Series?.Where(s => s.X.Length > 0 && s.Y.Length > 0 && !IsSeriesHidden(s)).ToList() ?? new List<PlotSeries>();
        if (series.Count == 0) return;

        string xHeader = string.IsNullOrWhiteSpace(XAxisTitle) ? "X" : XAxisTitle.Replace(" ", "_");
        string Num(double v) => double.IsNaN(v) ? string.Empty : v.ToString("G", CultureInfo.InvariantCulture);
        string XCell(double x) => XNameAt(x)?.Replace('\t', ' ') ?? Num(DisplayX(x));   // a name axis: the name
        string ColumnName(int i)
        {
            string name = series[i].Name ?? string.Empty;
            if (name.StartsWith('/')) name = name[1..];   // the legend-exclusion prefix is not part of the name
            return string.IsNullOrWhiteSpace(name) ? $"Series{i + 1}" : name;
        }

        var sb = new StringBuilder();
        if (series.All(s => s.X.Length == 1))
        {
            string yHeader = string.IsNullOrWhiteSpace(PrimaryYAxisTitle) ? "Y" : PrimaryYAxisTitle.Replace(" ", "_");
            sb.Append(xHeader).Append('\t').Append(yHeader).Append("\tSeries").AppendLine();
            for (int i = 0; i < series.Count; i++)
                sb.Append(XCell(series[i].X[0])).Append('\t').Append(Num(series[i].Y[0])).Append('\t').Append(ColumnName(i)).AppendLine();
        }
        else
        {
            var groups = new List<(double[] X, List<int> Members)>();
            for (int i = 0; i < series.Count; i++)
            {
                var x = series[i].X;
                int g = groups.FindIndex(gr => ReferenceEquals(gr.X, x) || (gr.X.Length == x.Length && gr.X.SequenceEqual(x)));
                if (g >= 0) groups[g].Members.Add(i);
                else groups.Add((x, new List<int> { i }));
            }

            for (int g = 0; g < groups.Count; g++)
            {
                if (g > 0) sb.Append('\t');
                sb.Append(xHeader);
                foreach (int i in groups[g].Members) sb.Append('\t').Append(ColumnName(i));
            }

            sb.AppendLine();
            int rows = groups.Max(gr => gr.X.Length);
            for (int row = 0; row < rows; row++)
            {
                for (int g = 0; g < groups.Count; g++)
                {
                    var (x, members) = groups[g];
                    if (g > 0) sb.Append('\t');
                    sb.Append(row < x.Length ? XCell(x[row]) : string.Empty);
                    foreach (int i in members)
                        sb.Append('\t').Append(row < x.Length && row < series[i].Y.Length ? Num(series[i].Y[row]) : string.Empty);
                }

                sb.AppendLine();
            }
        }

        try
        {
            var dp = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            dp.SetText(sb.ToString());
            Clipboard.SetContent(dp);
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("Copy Data: the clipboard refused the text: " + ex.Message);
            ShowNotice("Couldn't copy the data: " + ex.Message);
        }
    }

    // ==================================================================
    // Image export: publication styling — FilmSense Light, larger axis
    // titles (ticks ~2 pt smaller), near-invisible grid, black text.
    // Copy Image flattens onto opaque white: the clipboard's bitmap (DIB)
    // conversion — what most apps actually paste — turns transparent
    // pixels black, so the copy path must never rely on alpha.
    // Save Image As keeps the alpha channel (transparent PNG, 4x res).
    // ==================================================================

    private bool _exportMode;

    private static readonly FontFamily ExportFont =
        new("ms-appx:///Assets/Fonts/FilmSense-LightStandard.ttf#FilmSense Light");

    private const double ExportAxisTitleSize = 17;
    private const double ExportTickSize = 15;   // ~2 pt below the axis titles

    private sealed record ChromeState(FontFamily Font, double Size, Brush Fg);

    private ChromeState[]? _savedChrome;
    private Brush? _savedLegendBg;
    private Brush? _savedLegendBorder;
    private Thickness _savedLegendPadding;
    private Thickness _savedLegendMargin;

    private void ApplyExportChrome(bool on)
    {
        _exportMode = on;
        var tbs = new[] { TitleText, PrimaryYTitleText, SecondaryYTitleText, XTitleText };

        if (on)
        {
            _savedChrome = tbs.Select(tb => new ChromeState(tb.FontFamily, tb.FontSize, tb.Foreground)).ToArray();
            _savedLegendBg = LegendBorder.Background;
            _savedLegendBorder = LegendBorder.BorderBrush;

            // Exports RETAIN the plot's style: explicit appearance settings win; the FilmSense
            // publication defaults only fill the gaps. Sizes multiply by the supersample scale.
            var exportFont = ResolveFont(Appearance.FontFamilyName) ?? ExportFont;
            var exportFg = new SolidColorBrush(Appearance.TextColor ?? Colors.Black);
            double exportTitleSize = Appearance.TitleSize ?? ExportAxisTitleSize;
            foreach (var tb in tbs)
            {
                tb.FontFamily = exportFont;
                tb.FontSize = (ReferenceEquals(tb, TitleText)
                    ? Appearance.PlotTitleSize ?? exportTitleSize + 2
                    : exportTitleSize) * _exportScale;
                tb.Foreground = exportFg;
            }

            _savedLegendPadding = LegendBorder.Padding;
            LegendBorder.Padding = new Thickness(10 * _exportScale, 8 * _exportScale, 10 * _exportScale, 8 * _exportScale);
            _savedLegendMargin = LegendBorder.Margin;   // the legend's anchor inset, so a dragged legend lands in the same spot
            LegendBorder.Margin = new Thickness(_savedLegendMargin.Left * _exportScale, _savedLegendMargin.Top * _exportScale,
                _savedLegendMargin.Right * _exportScale, _savedLegendMargin.Bottom * _exportScale);

            LegendBorder.Background = new SolidColorBrush(Colors.White);
            LegendBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 214, 214, 214));
        }
        else if (_savedChrome != null)
        {
            for (int i = 0; i < tbs.Length; i++)
            {
                tbs[i].FontFamily = _savedChrome[i].Font;
                tbs[i].FontSize = _savedChrome[i].Size;
                tbs[i].Foreground = _savedChrome[i].Fg;
            }

            LegendBorder.Background = _savedLegendBg;
            LegendBorder.BorderBrush = _savedLegendBorder;
            LegendBorder.Padding = _savedLegendPadding;
            LegendBorder.Margin = _savedLegendMargin;
        }
    }

    /// <summary>In exports, curve colors picked for the dark UI (near white, e.g. the model overlay) turn dark gray so
    /// they still show on a white or transparent page.</summary>
    private Color ExportSafe(Color c) => _exportMode ? DarkenNearWhite(c) : c;

    private static Color DarkenNearWhite(Color c)
    {
        double luma = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;   // Rec. 601 weights
        return luma > 0.82 ? Color.FromArgb(c.A, 45, 45, 45) : c;
    }

    /// <summary>Export supersampling: the control is temporarily LAID OUT at scale x its size
    /// with every font / stroke / pad scaled to match, then rendered 1:1 — true re-rasterization.
    /// (RenderAsync's scaled overload only interpolates the 1x surface, which blurs text.)</summary>
    private double _exportScale = 1;

    private double ES(double v) => _exportMode ? v * _exportScale : v;

    /// <summary>Copies everything that affects rendering onto an export twin (same class, so
    /// private state copies directly). The twin shares the (read-only) series arrays.</summary>
    private void CopyExportStateTo(ScatterPlot t)
    {
        t._hiddenSeriesNames.UnionWith(_hiddenSeriesNames);   // before the series, which redraw the twin
        t.XNames.AddRange(XNames);
        t.Series = Series?.ToList() ?? new List<PlotSeries>();
        t.EmptyAxes = EmptyAxes;
        t._autoXTitle = _autoXTitle;
        t._autoDataTitle = _autoDataTitle;
        t._customXTitle = _customXTitle;
        t._customEnergyXTitle = _customEnergyXTitle;
        t._customY1Title = _customY1Title;
        t._customY2Title = _customY2Title;
        t._customDataTitle = _customDataTitle;
        t.XAxisTitle = XAxisTitle;
        t.DataTitle = DataTitle;
        t.PrimaryYAxisTitle = PrimaryYAxisTitle;
        t.SecondaryYAxisTitle = SecondaryYAxisTitle;
        t.ShowLegend = ShowLegend;
        t.ShowSecondaryAxis = ShowSecondaryAxis;
        t.AutoAxisFromSeries = AutoAxisFromSeries;

        t._logX = _logX;
        t._logY1 = _logY1;
        t._logY2 = _logY2;
        t.EnergyAxisHcEvNm = EnergyAxisHcEvNm;
        t._energyX = _energyX;
        t._zoomX.Lo = _zoomX.Lo;
        t._zoomX.Hi = _zoomX.Hi;
        t.UserXScaleActive = UserXScaleActive;
        t.UserPrimaryYScaleActive = UserPrimaryYScaleActive;
        t.PrimaryYAxisMinOverride = PrimaryYAxisMinOverride;
        t.PrimaryYAxisMaxOverride = PrimaryYAxisMaxOverride;
        t.SecondaryYAxisMinOverride = SecondaryYAxisMinOverride;
        t.SecondaryYAxisMaxOverride = SecondaryYAxisMaxOverride;
        t.XTickIncrement = XTickIncrement;
        t.Y1TickIncrement = Y1TickIncrement;
        t.Y2TickIncrement = Y2TickIncrement;

        t.Appearance.TitleSize = Appearance.TitleSize;
        t.Appearance.PlotTitleSize = Appearance.PlotTitleSize;
        t.Appearance.TickSize = Appearance.TickSize;
        t.Appearance.FontFamilyName = Appearance.FontFamilyName;
        t.Appearance.TextColor = Appearance.TextColor;
        t.Appearance.GridVisible = Appearance.GridVisible;
        t.Appearance.GridOpacity = Appearance.GridOpacity;
        t.Appearance.GridColor = Appearance.GridColor;
        t.Appearance.AxisColor = Appearance.AxisColor;
        t.Appearance.XMajorTicks = Appearance.XMajorTicks;
        t.Appearance.XMinorTicks = Appearance.XMinorTicks;
        t.Appearance.Y1MajorTicks = Appearance.Y1MajorTicks;
        t.Appearance.Y1MinorTicks = Appearance.Y1MinorTicks;
        t.Appearance.Y2MajorTicks = Appearance.Y2MajorTicks;
        t.Appearance.Y2MinorTicks = Appearance.Y2MinorTicks;

        t.LegendOptions.FontSize = LegendOptions.FontSize;
        t.LegendOptions.Horizontal = LegendOptions.Horizontal;
        t.LegendOptions.OutsideRight = LegendOptions.OutsideRight;
        t.LegendOptions.BackgroundColor = LegendOptions.BackgroundColor;
        t.LegendOptions.OutlineColor = LegendOptions.OutlineColor;
        foreach (var hidden in LegendOptions.HiddenNames)
            t.LegendOptions.HiddenNames.Add(hidden);
        // A smart-placed legend is placed again for the export (its sizes differ); a dragged one keeps its spot.
        double legendScale = _legendSmartPlaced ? 0 : _exportScaleForLegend();
        t._legendOffset.X = _legendOffset.X * legendScale;
        t._legendOffset.Y = _legendOffset.Y * legendScale;

        foreach (var kv in _seriesColorOverrides)
            t._seriesColorOverrides[kv.Key] = kv.Value;
        t.XReferenceLines.AddRange(XReferenceLines);
        t.YReferenceLines.AddRange(YReferenceLines);
        t.MatchGuide = MatchGuide;
        t.TextAnnotations.AddRange(TextAnnotations);
        t.ShadedRegions.AddRange(ShadedRegions);
        t.PointAnnotations.AddRange(PointAnnotations);
        t._cursorMode = _cursorMode;
        t._cursX1 = _cursX1;
        t._cursX2 = _cursX2;
    }

    // The twin's legend drag offset scales with the supersample so a user-positioned legend
    // lands in the same relative spot.
    private double _pendingExportScale = 1;
    private double _exportScaleForLegend() => _pendingExportScale;

    /// <summary>Renders an INVISIBLE off-screen twin of this plot at the supersample scale and
    /// returns its premultiplied BGRA pixels. The on-screen plot is never touched — no flash.</summary>
    private async Task<(byte[] Pixels, int Width, int Height)?> RenderExportPixelsAsync(double scale)
    {
        (byte[] Pixels, int Width, int Height)? result = null;
        await WithExportTwinAsync(scale, async twin =>
        {
            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(twin);
            var pixels = await rtb.GetPixelsAsync();
            result = (pixels.ToArray(), rtb.PixelWidth, rtb.PixelHeight);
        });
        return result;
    }

    /// <summary>Lays out an invisible export-styled twin of this plot at <paramref name="scale"/> x its size and hands
    /// it to <paramref name="use"/>; the on-screen plot is never restyled. False (logged) when it fails.</summary>
    private async Task<bool> WithExportTwinAsync(double scale, Func<ScatterPlot, Task> use)
    {
        if (Content is not Grid root || ActualWidth <= 0 || ActualHeight <= 0) return false;

        var twin = new ScatterPlot();
        var host = new Canvas
        {
            Width = 0,
            Height = 0,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        host.Children.Add(twin);
        Grid.SetRow(host, 0);
        Grid.SetColumn(host, 0);
        Grid.SetRowSpan(host, 3);
        Grid.SetColumnSpan(host, 3);
        root.Children.Add(host);

        try
        {
            scale = Math.Max(1, scale);
            _pendingExportScale = scale;
            twin.Width = ActualWidth * scale;
            twin.Height = ActualHeight * scale;
            CopyExportStateTo(twin);

            twin._exportScale = scale;
            twin.ApplyExportChrome(true);
            twin.UpdateLegend();
            UpdateLayout();
            twin.Redraw();
            twin.UpdateLayout();

            // Let the titles and tick labels measure, then lay out once more so text and legend positions are final
            // (as RenderSvgAsync does; the SVG reads positions directly).
            await Task.Yield();
            twin.Redraw();
            twin.UpdateLayout();
            twin.PlaceLegendClearOfData();

            await use(twin);
            return true;
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("Plot export: rendering the image failed: " + ex.Message);
            return false;
        }
        finally
        {
            _pendingExportScale = 1;
            host.Children.Clear();
            root.Children.Remove(host);
        }
    }

    private static async Task<InMemoryRandomAccessStream> EncodePngAsync(byte[] pixels, int width, int height, double dpi)
    {
        var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)width,
            (uint)height,
            dpi, dpi,
            pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }

    /// <summary>Copies the styled plot to the clipboard, flattened onto an opaque white
    /// background. The clipboard's bitmap (DIB) conversion — what most apps actually paste —
    /// turns transparent pixels black, so the copy path must never rely on alpha. Rendered at
    /// 4x with matching DPI (384) so pasted text stays crisp.</summary>
    public async Task CopyImageAsync()
    {
        if (await RenderExportPixelsAsync(4) is not { } r)
        {
            ShowNotice("Couldn't copy the plot image.");
            return;
        }

        try
        {
            var px = r.Pixels;
            for (int i = 0; i < px.Length; i += 4)
            {
                int inv = 255 - px[i + 3];    // premultiplied source over opaque white
                px[i] = (byte)Math.Min(255, px[i] + inv);
                px[i + 1] = (byte)Math.Min(255, px[i + 1] + inv);
                px[i + 2] = (byte)Math.Min(255, px[i + 2] + inv);
                px[i + 3] = 255;
            }

            var stream = await EncodePngAsync(px, r.Width, r.Height, 384);
            var dp = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            dp.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(dp);
            Clipboard.Flush();   // the image stays on the clipboard after FS Studio closes
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("Copy Image: the clipboard refused the image: " + ex.Message);
            ShowNotice("Couldn't copy the plot image: " + ex.Message);
        }
    }

    /// <summary>A short message on the plot when an export fails (the control has no notice bar of its own).</summary>
    private void ShowNotice(string text)
    {
        if (XamlRoot is null) return;
        new Flyout { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 } }.ShowAt(this);
    }

    /// <summary>Saves the styled plot as a transparent PNG at 4x resolution (384 dpi), or as SVG.</summary>
    public async Task SaveImageAsync()
    {
        IntPtr hwnd = App.MainWindow is null
            ? IntPtr.Zero
            : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = Services.LastFolder.Path
            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string stem = string.IsNullOrWhiteSpace(DataTitle)
            ? "Plot"
            : string.Join("_", DataTitle.Split(System.IO.Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        string? path = Tutorial.NativeOpenFileDialog.PickSaveFile(
            hwnd, start, "Save Plot Image", stem,
            ("Transparent PNG", ".png"), ("SVG vector", ".svg"));
        if (path is null) return;
        Services.LastFolder.Note(path);

        if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            await SaveSvgAsync(path);
            return;
        }

        if (await RenderExportPixelsAsync(4) is not { } r)
        {
            ShowNotice("Couldn't save the plot image.");
            return;
        }

        try
        {
            using var stream = await EncodePngAsync(r.Pixels, r.Width, r.Height, 384);
            var bytes = new byte[stream.Size];
            using (var reader = new DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }

            System.IO.File.WriteAllBytes(path, bytes);
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"Save Image: writing {path} failed: {ex.Message}");
            ShowNotice("Couldn't save the image: " + ex.Message);
        }
    }

    // ==================================================================
    // SVG export: serializes the export-styled visual tree (the same
    // renderer output as the PNG path) into a resolution-independent file.
    // ==================================================================

    /// <summary>Writes the plot as SVG from an export twin at 1x, like the PNG path, so the on-screen plot is never
    /// restyled (and its theme-following title colours are never replaced by fixed ones).</summary>
    private async Task SaveSvgAsync(string path)
    {
        string? svg = null;
        await WithExportTwinAsync(1, twin =>
        {
            svg = twin.BuildSvg();
            return Task.CompletedTask;
        });
        if (svg is null)
        {
            ShowNotice("Couldn't save the plot image.");
            return;
        }

        try
        {
            System.IO.File.WriteAllText(path, svg);
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"Save Image: writing {path} failed: {ex.Message}");
            ShowNotice("Couldn't save the image: " + ex.Message);
        }
    }

    /// <summary>
    /// Renders a NEW plot of <paramref name="request"/>'s series off-screen in the export style (white page, FilmSense
    /// fonts, near-white curves darkened) and returns it as SVG — the Analysis Report's figures. The plot is laid out
    /// inside <paramref name="host"/> (any panel in the live visual tree; nothing visible is added) and removed after.
    /// UI thread only. Null on failure.
    /// </summary>
    public static async Task<string?> RenderSvgAsync(Panel host, PlotRenderRequest request)
    {
        var plot = new ScatterPlot { Width = request.Width, Height = request.Height };
        var holder = new Canvas { Width = 0, Height = 0, Opacity = 0, IsHitTestVisible = false };
        holder.Children.Add(plot);
        host.Children.Add(holder);
        try
        {
            plot.Appearance.TickSize = request.TickSize;
            plot.Appearance.TitleSize = request.TitleSize;
            plot.LegendOptions.FontSize = request.LegendSize;
            plot._customY1Title = request.Y1Title;
            plot._customY2Title = request.Y2Title;
            plot.ShowLegend = request.Legend;
            plot.TitleText.Visibility = Visibility.Collapsed;
            if (request.XMarker is { } xm)
                plot.XReferenceLines.Add((xm.X, xm.Label, Color.FromArgb(255, 110, 110, 110)));

            plot.SetSeriesAndRedraw(request.Series, request.XTitle, string.Empty);
            if (request.XRange is { } xr && xr.Max > xr.Min)
            {
                // After setting the series: a new X title resets the zoom.
                plot._zoomX.Lo = xr.Min;
                plot._zoomX.Hi = xr.Max;
            }

            plot._exportScale = 1;
            plot.ApplyExportChrome(true);
            plot.UpdateLegend();
            host.UpdateLayout();
            plot.Redraw();
            plot.UpdateLayout();

            // Let the tick labels measure, then lay out once more so text positions are final.
            await Task.Yield();
            plot.Redraw();
            plot.UpdateLayout();
            plot.PlaceLegendClearOfData();
            return plot.BuildSvg();
        }
        catch
        {
            return null;
        }
        finally
        {
            holder.Children.Clear();
            host.Children.Remove(holder);
        }
    }

    private static string SvgNum(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string SvgColor(Brush? b) => b is SolidColorBrush sc
        ? $"#{sc.Color.R:X2}{sc.Color.G:X2}{sc.Color.B:X2}"
        : "#000000";

    private static double SvgOpacity(Brush? b) => b is SolidColorBrush sc ? sc.Color.A / 255.0 : 1;

    private static string SvgEsc(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string SvgDash(Shape shape)
    {
        if (shape.StrokeDashArray is not { Count: > 0 } d) return string.Empty;
        // XAML dash units are multiples of stroke thickness; SVG wants absolute units.
        var abs = d.Select(v => SvgNum(v * Math.Max(0.1, shape.StrokeThickness)));
        return $" stroke-dasharray=\"{string.Join(",", abs)}\"";
    }

    private static int s_svgCount;   // numbers the SVGs built this session (their clip ids)

    private string BuildSvg()
    {
        double w = Math.Max(1, ActualWidth), h = Math.Max(1, ActualHeight);
        var sb = new StringBuilder();
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(SvgNum(w))
          .Append("\" height=\"").Append(SvgNum(h))
          .Append("\" viewBox=\"0 0 ").Append(SvgNum(w)).Append(' ').Append(SvgNum(h)).Append("\">\n");

        string fontFamily = (Appearance.FontFamilyName ?? "FilmSense Light") + ", Segoe UI, sans-serif";
        var off = PlotCanvas.TransformToVisual(this).TransformPoint(new Point(0, 0));

        // Clipped traces and fills (a pinned scale cuts them at the frame) reference a clipPath, written before first use.
        // The ids are unique to this SVG: the Analysis Report puts all its figures in one HTML page, where ids are shared.
        string idPrefix = $"plot{++s_svgCount}-clip";
        var clipIds = new Dictionary<Rect, string>();
        string ClipTo(Rect rc)
        {
            if (!clipIds.TryGetValue(rc, out var id))
            {
                id = idPrefix + clipIds.Count;
                clipIds[rc] = id;
                sb.Append($"<clipPath id=\"{id}\"><rect x=\"{SvgNum(rc.X + off.X)}\" y=\"{SvgNum(rc.Y + off.Y)}\" width=\"{SvgNum(rc.Width)}\" height=\"{SvgNum(rc.Height)}\" /></clipPath>\n");
            }

            return $" clip-path=\"url(#{id})\"";
        }
        string ClipOf(UIElement el) => el.Clip is RectangleGeometry g ? ClipTo(g.Rect) : string.Empty;

        foreach (var child in PlotCanvas.Children)
        {
            if (child is UIElement { Visibility: Visibility.Collapsed }) continue;
            switch (child)
            {
                case Line ln when ln.Stroke is not null:
                    sb.Append($"<line x1=\"{SvgNum(ln.X1 + off.X)}\" y1=\"{SvgNum(ln.Y1 + off.Y)}\" x2=\"{SvgNum(ln.X2 + off.X)}\" y2=\"{SvgNum(ln.Y2 + off.Y)}\" stroke=\"{SvgColor(ln.Stroke)}\" stroke-opacity=\"{SvgNum(SvgOpacity(ln.Stroke))}\" stroke-width=\"{SvgNum(ln.StrokeThickness)}\"{SvgDash(ln)} />\n");
                    break;

                case Polyline pl when pl.Points.Count > 1:
                {
                    string clip = ClipOf(pl);
                    string join = pl.StrokeLineJoin == PenLineJoin.Round ? " stroke-linejoin=\"round\"" : string.Empty;
                    sb.Append("<polyline fill=\"none\" points=\"");
                    foreach (var p in pl.Points)
                        sb.Append(SvgNum(p.X + off.X)).Append(',').Append(SvgNum(p.Y + off.Y)).Append(' ');
                    sb.Append($"\" stroke=\"{SvgColor(pl.Stroke)}\" stroke-opacity=\"{SvgNum(SvgOpacity(pl.Stroke))}\" stroke-width=\"{SvgNum(pl.StrokeThickness)}\"{join}{SvgDash(pl)}{clip} />\n");
                    break;
                }

                case Polygon pg when pg.Points.Count > 2:
                {
                    string clip = ClipOf(pg);
                    sb.Append("<polygon points=\"");
                    foreach (var p in pg.Points)
                        sb.Append(SvgNum(p.X + off.X)).Append(',').Append(SvgNum(p.Y + off.Y)).Append(' ');
                    sb.Append($"\" fill=\"{SvgColor(pg.Fill)}\" fill-opacity=\"{SvgNum(SvgOpacity(pg.Fill))}\"{clip} />\n");
                    break;
                }

                case Canvas hatch:
                {
                    // A hatched band: its lines in the band's own coordinates, clipped to the band.
                    double hx = Canvas.GetLeft(hatch), hy = Canvas.GetTop(hatch);
                    if (!double.IsFinite(hx) || !double.IsFinite(hy)) break;
                    string clip = hatch.Clip is RectangleGeometry hg
                        ? ClipTo(new Rect(hg.Rect.X + hx, hg.Rect.Y + hy, hg.Rect.Width, hg.Rect.Height))
                        : string.Empty;
                    sb.Append($"<g{clip}>\n");
                    foreach (var hl in hatch.Children.OfType<Line>())
                        sb.Append($"<line x1=\"{SvgNum(hl.X1 + hx + off.X)}\" y1=\"{SvgNum(hl.Y1 + hy + off.Y)}\" x2=\"{SvgNum(hl.X2 + hx + off.X)}\" y2=\"{SvgNum(hl.Y2 + hy + off.Y)}\" stroke=\"{SvgColor(hl.Stroke)}\" stroke-opacity=\"{SvgNum(SvgOpacity(hl.Stroke))}\" stroke-width=\"{SvgNum(hl.StrokeThickness)}\" />\n");
                    sb.Append("</g>\n");
                    break;
                }

                case Border { Child: TextBlock readout } bd when !string.IsNullOrEmpty(readout.Text):
                {
                    // The cursor-pair readout: its box, then one text line per row.
                    double bx = Canvas.GetLeft(bd), by = Canvas.GetTop(bd);
                    if (!double.IsFinite(bx) || !double.IsFinite(by)) break;
                    sb.Append($"<rect x=\"{SvgNum(bx + off.X)}\" y=\"{SvgNum(by + off.Y)}\" width=\"{SvgNum(bd.ActualWidth)}\" height=\"{SvgNum(bd.ActualHeight)}\" rx=\"{SvgNum(bd.CornerRadius.TopLeft)}\" fill=\"{SvgColor(bd.Background)}\" fill-opacity=\"{SvgNum(SvgOpacity(bd.Background))}\"");
                    if (bd.BorderBrush is not null && bd.BorderThickness.Left > 0)
                        sb.Append($" stroke=\"{SvgColor(bd.BorderBrush)}\" stroke-opacity=\"{SvgNum(SvgOpacity(bd.BorderBrush))}\" stroke-width=\"{SvgNum(bd.BorderThickness.Left)}\"");
                    sb.Append(" />\n");
                    string[] rows = readout.Text.Split('\n');
                    double rowHeight = readout.ActualHeight > 0 ? readout.ActualHeight / rows.Length : readout.FontSize * 1.33;
                    double tx = bx + bd.BorderThickness.Left + bd.Padding.Left, ty = by + bd.BorderThickness.Top + bd.Padding.Top;
                    for (int i = 0; i < rows.Length; i++)
                        sb.Append($"<text x=\"{SvgNum(tx + off.X)}\" y=\"{SvgNum(ty + off.Y + i * rowHeight + readout.FontSize * 0.82)}\" font-family=\"{fontFamily}\" font-size=\"{SvgNum(readout.FontSize)}\" fill=\"{SvgColor(readout.Foreground)}\" xml:space=\"preserve\">{SvgEsc(rows[i])}</text>\n");
                    break;
                }

                case Rectangle rc:
                {
                    double x = Canvas.GetLeft(rc), y = Canvas.GetTop(rc);
                    if (!double.IsFinite(x) || !double.IsFinite(y)) break;
                    sb.Append($"<rect x=\"{SvgNum(x + off.X)}\" y=\"{SvgNum(y + off.Y)}\" width=\"{SvgNum(rc.Width)}\" height=\"{SvgNum(rc.Height)}\"");
                    sb.Append(rc.Fill is SolidColorBrush ? $" fill=\"{SvgColor(rc.Fill)}\" fill-opacity=\"{SvgNum(SvgOpacity(rc.Fill))}\"" : " fill=\"none\"");
                    if (rc.Stroke is not null)
                        sb.Append($" stroke=\"{SvgColor(rc.Stroke)}\" stroke-opacity=\"{SvgNum(SvgOpacity(rc.Stroke))}\" stroke-width=\"{SvgNum(rc.StrokeThickness)}\"{SvgDash(rc)}");
                    sb.Append(" />\n");
                    break;
                }

                case Microsoft.UI.Xaml.Shapes.Path { Tag: MarkerPathTag, Data: GeometryGroup markerGroup } markerPath:
                {
                    string fill = markerPath.Fill is SolidColorBrush
                        ? $" fill=\"{SvgColor(markerPath.Fill)}\" fill-opacity=\"{SvgNum(SvgOpacity(markerPath.Fill))}\"" : " fill=\"none\"";
                    string stroke = markerPath.Stroke is not null && markerPath.StrokeThickness > 0
                        ? $" stroke=\"{SvgColor(markerPath.Stroke)}\" stroke-width=\"{SvgNum(markerPath.StrokeThickness)}\"" : "";
                    foreach (var g in markerGroup.Children.OfType<EllipseGeometry>())
                        sb.Append($"<ellipse cx=\"{SvgNum(g.Center.X + off.X)}\" cy=\"{SvgNum(g.Center.Y + off.Y)}\" rx=\"{SvgNum(g.RadiusX)}\" ry=\"{SvgNum(g.RadiusY)}\"{fill}{stroke} />\n");
                    break;
                }

                case Ellipse el:
                {
                    double x = Canvas.GetLeft(el), y = Canvas.GetTop(el);
                    if (!double.IsFinite(x) || !double.IsFinite(y)) break;
                    double rx = el.Width / 2, ry = el.Height / 2;
                    sb.Append($"<ellipse cx=\"{SvgNum(x + off.X + rx)}\" cy=\"{SvgNum(y + off.Y + ry)}\" rx=\"{SvgNum(rx)}\" ry=\"{SvgNum(ry)}\"");
                    sb.Append(el.Fill is SolidColorBrush ? $" fill=\"{SvgColor(el.Fill)}\" fill-opacity=\"{SvgNum(SvgOpacity(el.Fill))}\"" : " fill=\"none\"");
                    if (el.Stroke is not null && el.StrokeThickness > 0)
                        sb.Append($" stroke=\"{SvgColor(el.Stroke)}\" stroke-width=\"{SvgNum(el.StrokeThickness)}\"");
                    sb.Append(" />\n");
                    break;
                }

                case TextBlock tb when !string.IsNullOrEmpty(tb.Text):
                {
                    double x = Canvas.GetLeft(tb), y = Canvas.GetTop(tb);
                    if (!double.IsFinite(x) || !double.IsFinite(y)) break;
                    // A slanted name of the name axis: the text ends at its turning point (wherever another font
                    // would end it) and turns about it.
                    string turned = string.Empty;
                    if (tb.RenderTransform is RotateTransform { Angle: not 0 } turn)
                    {
                        turned = $" text-anchor=\"end\" transform=\"rotate({SvgNum(turn.Angle)} {SvgNum(x + off.X + turn.CenterX)} {SvgNum(y + off.Y + turn.CenterY)})\"";
                        x += turn.CenterX;
                    }

                    sb.Append($"<text x=\"{SvgNum(x + off.X)}\" y=\"{SvgNum(y + off.Y + tb.FontSize * 0.82)}\" font-family=\"{fontFamily}\" font-size=\"{SvgNum(tb.FontSize)}\" fill=\"{SvgColor(tb.Foreground)}\"{turned}>{SvgEsc(tb.Text)}</text>\n");
                    break;
                }
            }
        }

        void EmitTitle(TextBlock tb, int rotate)
        {
            if (tb.Visibility == Visibility.Collapsed || string.IsNullOrWhiteSpace(tb.Text)) return;
            Point c;
            try
            {
                // The centre, transformed: the Y titles' rotation (about their centre) moves their corners, not it.
                c = tb.TransformToVisual(this).TransformPoint(new Point(tb.ActualWidth / 2, tb.ActualHeight / 2));
            }
            catch
            {
                return;
            }

            double cx = c.X;
            double cy = c.Y;
            string transform = rotate != 0 ? $" transform=\"rotate({rotate} {SvgNum(cx)} {SvgNum(cy)})\"" : string.Empty;
            sb.Append($"<text x=\"{SvgNum(cx)}\" y=\"{SvgNum(cy)}\" text-anchor=\"middle\" dominant-baseline=\"central\" font-family=\"{fontFamily}\" font-size=\"{SvgNum(tb.FontSize)}\" fill=\"{SvgColor(tb.Foreground)}\"{transform}>{SvgEsc(tb.Text)}</text>\n");
        }

        EmitTitle(TitleText, 0);
        EmitTitle(XTitleText, 0);
        EmitTitle(PrimaryYTitleText, -90);
        EmitTitle(SecondaryYTitleText, 90);

        if (LegendBorder.Visibility == Visibility.Visible)
        {
            try
            {
                var lp = LegendBorder.TransformToVisual(this).TransformPoint(new Point(0, 0));
                if (LegendOptions.BackgroundColor is not null || LegendOptions.OutlineColor is not null || _legendBackdrop)
                {
                    var legendBg = LegendOptions.BackgroundColor ?? (_legendBackdrop ? LegendBackdropColor : Colors.Transparent);
                    string legendStroke = LegendOptions.OutlineColor is { } lo
                        ? $" stroke=\"#{lo.R:X2}{lo.G:X2}{lo.B:X2}\""
                        : string.Empty;
                    sb.Append($"<rect x=\"{SvgNum(lp.X)}\" y=\"{SvgNum(lp.Y)}\" width=\"{SvgNum(LegendBorder.ActualWidth)}\" height=\"{SvgNum(LegendBorder.ActualHeight)}\" rx=\"6\" fill=\"#{legendBg.R:X2}{legendBg.G:X2}{legendBg.B:X2}\" fill-opacity=\"{SvgNum(legendBg.A / 255.0)}\"{legendStroke} />\n");
                }
                foreach (var rowObj in LegendStack.Children)
                {
                    if (rowObj is not StackPanel row) continue;
                    foreach (var cell in row.Children)
                    {
                        Point cp;
                        try
                        {
                            cp = ((UIElement)cell).TransformToVisual(this).TransformPoint(new Point(0, 0));
                        }
                        catch
                        {
                            continue;
                        }

                        switch (cell)
                        {
                            case Rectangle sw:
                                sb.Append($"<rect x=\"{SvgNum(cp.X)}\" y=\"{SvgNum(cp.Y)}\" width=\"{SvgNum(sw.Width)}\" height=\"{SvgNum(sw.Height)}\" rx=\"2\" fill=\"{SvgColor(sw.Fill)}\" />\n");
                                break;
                            case Line lsw:
                                sb.Append($"<line x1=\"{SvgNum(cp.X)}\" y1=\"{SvgNum(cp.Y + lsw.Y1)}\" x2=\"{SvgNum(cp.X + 24)}\" y2=\"{SvgNum(cp.Y + lsw.Y1)}\" stroke=\"{SvgColor(lsw.Stroke)}\" stroke-width=\"{SvgNum(lsw.StrokeThickness)}\"{SvgDash(lsw)} />\n");
                                break;
                            case Ellipse esw:
                            {
                                // An outline marker's swatch is a ring: transparent fill, coloured stroke.
                                string swFill = $" fill=\"{SvgColor(esw.Fill)}\" fill-opacity=\"{SvgNum(SvgOpacity(esw.Fill))}\"";
                                string swStroke = esw.Stroke is not null && esw.StrokeThickness > 0
                                    ? $" stroke=\"{SvgColor(esw.Stroke)}\" stroke-width=\"{SvgNum(esw.StrokeThickness)}\""
                                    : string.Empty;
                                sb.Append($"<ellipse cx=\"{SvgNum(cp.X + esw.Width / 2)}\" cy=\"{SvgNum(cp.Y + esw.Height / 2)}\" rx=\"{SvgNum(esw.Width / 2)}\" ry=\"{SvgNum(esw.Height / 2)}\"{swFill}{swStroke} />\n");
                                break;
                            }
                            case TextBlock tbl when !string.IsNullOrEmpty(tbl.Text):
                                sb.Append($"<text x=\"{SvgNum(cp.X)}\" y=\"{SvgNum(cp.Y + tbl.FontSize * 0.82)}\" font-family=\"{fontFamily}\" font-size=\"{SvgNum(tbl.FontSize)}\" fill=\"{SvgColor(tbl.Foreground)}\">{SvgEsc(tbl.Text)}</text>\n");
                                break;
                        }
                    }
                }
            }
            catch
            {
                // Legend serialization is best-effort.
            }
        }

        sb.Append("</svg>\n");
        return sb.ToString();
    }

    /// <summary>Keeps the rubber band on the canvas (a redraw clears it) and above everything else.</summary>
    private void EnsureZoomRect()
    {
        var kids = PlotCanvas.Children;
        if (kids.IndexOf(_rubberBand) < 0) kids.Add(_rubberBand);
        Canvas.SetZIndex(_rubberBand, RubberBandZ);
    }

    private const int RubberBandZ = 10_000;

    /// <summary>The X range on screen in drawn units: the last drawn axis, or the data extents before the first draw.</summary>
    private (double xmin, double xmax) GetCurrentVisibleXRange()
    {
        var (lo, hi) = (_shownX.Lo, _shownX.Hi);
        if (double.IsFinite(lo) && double.IsFinite(hi) && hi > lo) return (lo, hi);
        if (Series is { } all && TrySpan(all.SelectMany(s => s.X).Select(TX), out lo, out hi)) return (lo, hi);
        return (double.NaN, double.NaN);
    }

    /// <summary>Canvas X → real data X through the visible range and the frame as last drawn (a hidden right-axis
    /// series leaves no right axis; zoom release uses the same mapping).</summary>
    private bool TryPixelXToDataX(double pxX, out double dataX)
    {
        var frame = PlotArea(_hasSecondaryDrawn);
        if (frame.Width <= 0)
        {
            dataX = double.NaN;
            return false;
        }

        var (lo, hi) = GetCurrentVisibleXRange();
        dataX = InvX(Lerp(lo, hi, frame.FractionX(pxX)));
        return double.IsFinite(dataX);
    }

    /// <summary>Smallest and largest finite value (on ties the earliest is kept); false when there is none.</summary>
    private static bool TrySpan(IEnumerable<double> values, out double lo, out double hi)
    {
        bool found = false;
        lo = hi = double.NaN;
        foreach (double v in values)
        {
            if (!double.IsFinite(v)) continue;
            if (!found)
            {
                lo = hi = v;
                found = true;
            }
            else if (v < lo)
            {
                lo = v;
            }
            else if (v > hi)
            {
                hi = v;
            }
        }

        return found;
    }

    // ==================================================================
    // Rendering
    // ==================================================================
    public void Redraw()
    {
        PlotCanvas.Children.Clear();
        _nameTicks = null;
        _xLabelDepth = 0;
        ApplyCanvasClip();
        var (gridColor, axisColor, textColor) = GetThemeColors();

        var drawable = new List<PlotSeries>();
        foreach (var s in Series ?? Enumerable.Empty<PlotSeries>())
        {
            if (s.X.Length > 0 && s.Y.Length > 0 && !IsSeriesHidden(s)) drawable.Add(s);
        }

        if (drawable.Count == 0)
        {
            DrawEmptyAxes(gridColor, axisColor, textColor);
            EnsureZoomRect();
            return;
        }

        if (!TrySpan(drawable.SelectMany(s => s.X).Select(TX), out double dataLo, out double dataHi))
        {
            DrawCenteredText(_logX ? "No positive X data for the log scale" : "No Data", textColor);
            EnsureZoomRect();
            return;
        }

        // A name axis shows every name, with or without a marker.
        var named = NameAxisSpan();
        if (named is { } names)
        {
            dataLo = Math.Min(dataLo, names.Lo);
            dataHi = Math.Max(dataHi, names.Hi);
        }

        double xMin = double.IsNaN(_zoomX.Lo) ? dataLo : _zoomX.Lo;
        double xMax = double.IsNaN(_zoomX.Hi) ? dataHi : _zoomX.Hi;
        if (xMax <= xMin)
        {
            xMin -= 1;
            xMax += 1;
        }

        var leftSeries = drawable.FindAll(s => !IsSecondary(s.YAxisId));
        var rightSeries = drawable.FindAll(s => IsSecondary(s.YAxisId));
        var (y1Lo, y1Hi) = VisibleYExtent(leftSeries, xMin, xMax, 0, 5,
            TY1(PrimaryYAxisMinOverride), TY1(PrimaryYAxisMaxOverride), TY1);
        var (y2Lo, y2Hi) = VisibleYExtent(rightSeries, xMin, xMax, 0, 1,
            TY2(SecondaryYAxisMinOverride), TY2(SecondaryYAxisMaxOverride), TY2);

        // A narrow figure (e.g. a two-column publication preview) reads best with about four intervals over the
        // exact span. Judged in logical pixels so the supersampled export twin keeps the on-screen ticks.
        bool compactX = PlotArea(_hasSecondaryDrawn).Width / (_exportMode ? _exportScale : 1) < 460;

        // On a name axis the names are the ticks, so its range is kept as it is.
        var x = named is null ? PlanXAxis(xMin, xMax, _zoomX.Hi > _zoomX.Lo, _logX, compactX) : new AxisPlan(xMin, xMax, 0);
        var y1 = PlanYAxis(y1Lo, y1Hi, double.IsFinite(PrimaryYAxisMinOverride) || double.IsFinite(PrimaryYAxisMaxOverride), _logY1);
        bool dual = rightSeries.Count > 0;
        var y2 = dual
            ? PlanYAxis(y2Lo, y2Hi, double.IsFinite(SecondaryYAxisMinOverride) || double.IsFinite(SecondaryYAxisMaxOverride), _logY2)
            : new AxisPlan(0, 1, 1);

        _shownX = new AxisSpan(x.Lo, x.Hi);
        _shownY1 = new AxisSpan(y1.Lo, y1.Hi);
        _shownY2 = dual ? new AxisSpan(y2.Lo, y2.Hi) : AxisSpan.None;
        _hasSecondaryDrawn = dual;

        double xStep = WithManualStep(x.Step, XTickIncrement, x.Lo, x.Hi);
        double y1Step = WithManualStep(y1.Step, Y1TickIncrement, y1.Lo, y1.Hi);
        LayOutNameAxis(x.Lo, x.Hi, dual, textColor);   // before the frame: slanted names deepen the strip under it
        var frame = PlotArea(dual);

        DrawAxesAligned(x.Lo, x.Hi, xStep, y1.Lo, y1.Hi, y1Step, y2.Lo, y2.Hi, dual, frame, gridColor, axisColor, textColor);
        DrawShadedRegions(frame, x.Lo, x.Hi, textColor);
        foreach (var s in drawable)
        {
            if (s.IsScatter) DrawScatterPoints(s, frame, x.Lo, x.Hi, y1.Lo, y1.Hi, y2.Lo, y2.Hi, s.YAxisId);
            else DrawSeries(s, frame, x.Lo, x.Hi, y1.Lo, y1.Hi, y2.Lo, y2.Hi, s.YAxisId);
        }

        DrawXReferenceLines(frame, x.Lo, x.Hi, textColor, axisColor);
        DrawYReferenceLines(frame, y1.Lo, y1.Hi, textColor, axisColor);
        DrawMatchGuide(frame, x.Lo, x.Hi, y1.Lo, y1.Hi, textColor);
        DrawPointAnnotations(frame, x.Lo, x.Hi, y1.Lo, y1.Hi, y2.Lo, y2.Hi, textColor);
        DrawTextAnnotations(frame, x.Lo, x.Hi, y1.Lo, y1.Hi, textColor);
        DrawCursors(frame, axisColor, textColor);
        EnsureZoomRect();
    }

    /// <summary>Bounds and tick spacing chosen for one axis (drawn units).</summary>
    private readonly record struct AxisPlan(double Lo, double Hi, double Step);

    private static AxisPlan PlanXAxis(double lo, double hi, bool zoomed, bool log, bool compact)
    {
        // A zoom keeps exactly the selected range; only the gridline spacing is chosen inside it.
        if (zoomed) return new AxisPlan(lo, hi, compact ? (hi - lo) / 4 : NiceStep(lo, hi, XTickTarget));
        if (log) return Decades(lo, hi);

        double a, b, step;
        if (compact) SmallAxis(lo, hi, out a, out b, out step);
        else NiceAxis(lo, hi, XTickTarget, out a, out b, out step);
        return new AxisPlan(a, b, step);
    }

    private static AxisPlan PlanYAxis(double lo, double hi, bool pinned, bool log)
    {
        if (pinned)
        {
            // A custom scale keeps its exact bounds; only the gridline spacing is chosen.
            if (hi <= lo)
            {
                lo -= 1;
                hi += 1;
            }

            return new AxisPlan(lo, hi, NiceStep(lo, hi, YTickTarget));
        }

        if (log) return Decades(lo, hi);
        NiceAxis(lo, hi, YTickTarget, out double a, out double b, out double step);
        return new AxisPlan(a, b, step);
    }

    /// <summary>Whole decades on a log axis, labeled at most about eight times.</summary>
    private static AxisPlan Decades(double lo, double hi)
    {
        double first = Math.Floor(lo), last = Math.Ceiling(hi);
        if (last <= first) last = first + 1;
        return new AxisPlan(first, last, Math.Max(1, Math.Ceiling((last - first) / 8)));
    }

    /// <summary>The Axis Options increment (displayed units) when set and sane; past 500 lines it is treated as a typo.</summary>
    private static double WithManualStep(double automatic, double manual, double lo, double hi)
        => manual > 0 && (hi - lo) / manual <= 500 ? manual : automatic;

    private static double NiceStep(double lo, double hi, int target)
    {
        NiceAxis(lo, hi, target, out _, out _, out double step);
        return step;
    }

    /// <summary>
    /// Axes an EMPTY plot draws (instead of a "No Data" message): the range/titles of what the graph
    /// will show once data arrives. Null = <see cref="EmptyAxesSpec.Generic"/> from the X title.
    /// Set before <see cref="SetSeriesAndRedraw"/>; a user zoom / custom scale still wins.
    /// </summary>
    public EmptyAxesSpec? EmptyAxes { get; set; }

    /// <summary>An empty plot still shows real axes: the <see cref="EmptyAxes"/> ranges with gridlines, ticks and titles.</summary>
    private void DrawEmptyAxes(Color gridColor, Color axisColor, Color textColor)
    {
        var spec = EmptyAxes ?? EmptyAxesSpec.Generic(_autoXTitle);
        bool dual = !string.IsNullOrEmpty(spec.Y2Label);
        if (AutoAxisFromSeries)
        {
            PrimaryYAxisTitle = _customY1Title ?? WithUnits(spec.Y1Label);
            SecondaryYAxisTitle = dual ? _customY2Title ?? WithUnits(spec.Y2Label!) : string.Empty;
            ShowSecondaryAxis = dual;
        }

        var x = DrawnInterval(spec.XMin, spec.XMax, TX);
        if (NameAxisSpan() is { } names) x = names;
        if (_zoomX.Hi > _zoomX.Lo) x = _zoomX;
        var y1 = DrawnInterval(spec.Y1Min, spec.Y1Max, TY1);
        if (double.IsFinite(PrimaryYAxisMinOverride)) y1.Lo = TY1(PrimaryYAxisMinOverride);
        if (double.IsFinite(PrimaryYAxisMaxOverride)) y1.Hi = TY1(PrimaryYAxisMaxOverride);
        if (!(y1.Hi > y1.Lo)) y1 = new AxisSpan(0, 1);
        var y2 = dual ? DrawnInterval(spec.Y2Min, spec.Y2Max, TY2) : new AxisSpan(0, 1);

        // The spec's bounds are used as they are (Psi 0–90 reads as a range, not a snapped axis), with its own
        // spacing on a linear axis and a nice one otherwise.
        double xStep = spec.XTick > 0 && !_logX && !_energyX ? spec.XTick : NiceStep(x.Lo, x.Hi, XTickTarget);
        double y1Step = spec.Y1Tick > 0 && !_logY1 ? spec.Y1Tick : NiceStep(y1.Lo, y1.Hi, YTickTarget);
        xStep = WithManualStep(xStep, XTickIncrement, x.Lo, x.Hi);
        y1Step = WithManualStep(y1Step, Y1TickIncrement, y1.Lo, y1.Hi);

        _shownX = x;
        _shownY1 = y1;
        _shownY2 = dual ? y2 : AxisSpan.None;
        _hasSecondaryDrawn = dual;
        LayOutNameAxis(x.Lo, x.Hi, dual, textColor);
        DrawAxesAligned(x.Lo, x.Hi, xStep, y1.Lo, y1.Hi, y1Step, y2.Lo, y2.Hi, dual, PlotArea(dual),
            gridColor, axisColor, textColor);
    }

    /// <summary>
    /// Spec bounds in drawn units, ascending (the eV transform flips them). A bound the transform cannot take
    /// (Delta's −90 on a log axis, say) or a zero-width pair gives 0..1.
    /// </summary>
    private static AxisSpan DrawnInterval(double lo, double hi, Func<double, double> toDrawn)
    {
        double a = toDrawn(lo), b = toDrawn(hi);
        if (!double.IsFinite(a) || !double.IsFinite(b) || a == b) return new AxisSpan(0, 1);
        return a < b ? new AxisSpan(a, b) : new AxisSpan(b, a);
    }

    /// <summary>
    /// Full-height vertical reference lines at given data-X values, each with an optional top label
    /// (e.g. the selected dynamic time point(s)). Set imperatively, then call <see cref="Redraw"/> /
    /// <see cref="SetSeriesAndRedraw"/>. Drawn as an overlay (NOT a data series) so they never perturb
    /// the Y autoscale, never appear in the legend/copy, and always reach the x-axis baseline.
    /// Optional <c>Color</c> overrides the theme axis stroke.
    /// </summary>
    public List<(double X, string Label, Color? Color)> XReferenceLines { get; } = new();

    /// <summary>
    /// Full-width horizontal reference lines at given primary-Y values (same overlay rules as
    /// <see cref="XReferenceLines"/>).
    /// </summary>
    public List<(double Y, string Label, Color? Color)> YReferenceLines { get; } = new();

    /// <summary>
    /// Optional double-headed arrow between two data coordinates. When <c>Horizontal</c> is false,
    /// <c>From</c>/<c>To</c> are X values (wavelength); when true, they are primary Y values (Ψ).
    /// </summary>
    public (double From, double To, bool Horizontal, string Label)? MatchGuide { get; set; }

    private void DrawXReferenceLines(FrameBox rect, double axisXMin, double axisXMax, Color textColor, Color axisColor)
    {
        if (XReferenceLines.Count == 0 || axisXMax <= axisXMin || rect.Width <= 0) return;
        foreach (var (x, label, color) in XReferenceLines)
        {
            double txv = TX(x);
            if (!double.IsFinite(txv) || txv < axisXMin || txv > axisXMax) continue;
            double px = rect.Left + (txv - axisXMin) / (axisXMax - axisXMin) * rect.Width;
            var stroke = new SolidColorBrush(ExportSafe(color ?? axisColor));
            PlotCanvas.Children.Add(new Line
            {
                X1 = px,
                Y1 = rect.Top,
                X2 = px,
                Y2 = rect.Bottom,
                Stroke = stroke,
                StrokeThickness = ES(color.HasValue ? 2 : 1),
                StrokeDashArray = new DoubleCollection { 4, 4 },
                IsHitTestVisible = false,
                Tag = DataLineTag,
            });
            if (!string.IsNullOrEmpty(label))
            {
                double lx = px + ES(3);
                if (lx > rect.Right - ES(50)) lx = px - ES(50);
                AddText(lx, rect.Top, label, color is { } c ? ExportSafe(c) : textColor);
            }
        }
    }

    private void DrawYReferenceLines(FrameBox rect, double axisYMin, double axisYMax, Color textColor, Color axisColor)
    {
        if (YReferenceLines.Count == 0 || axisYMax <= axisYMin || rect.Height <= 0) return;
        foreach (var (y, label, color) in YReferenceLines)
        {
            double tyv = TY1(y);
            if (!double.IsFinite(tyv) || tyv < axisYMin || tyv > axisYMax) continue;
            double py = rect.Top + (1.0 - (tyv - axisYMin) / (axisYMax - axisYMin)) * rect.Height;
            var stroke = new SolidColorBrush(ExportSafe(color ?? axisColor));
            PlotCanvas.Children.Add(new Line
            {
                X1 = rect.Left,
                Y1 = py,
                X2 = rect.Right,
                Y2 = py,
                Stroke = stroke,
                StrokeThickness = ES(color.HasValue ? 2 : 1),
                StrokeDashArray = new DoubleCollection { 4, 4 },
                IsHitTestVisible = false,
                Tag = DataLineTag,
            });
            if (!string.IsNullOrEmpty(label))
            {
                double ly = py - ES(14);
                if (ly < rect.Top) ly = py + ES(2);
                AddText(rect.Left + ES(4), ly, label, color is { } c ? ExportSafe(c) : textColor);
            }
        }
    }

    private void DrawMatchGuide(
        FrameBox rect,
        double axisXMin, double axisXMax,
        double axisYMin, double axisYMax,
        Color textColor)
    {
        if (MatchGuide is not { } g) return;
        var (from, to, horizontal, label) = g;
        from = horizontal ? TY1(from) : TX(from);
        to = horizontal ? TY1(to) : TX(to);
        if (!double.IsFinite(from) || !double.IsFinite(to)) return;

        Color accent = Color.FromArgb(255, 255, 90, 82);
        var brush = new SolidColorBrush(accent);

        if (!horizontal)
        {
            // Arrow between two vertical (wavelength) guides — drawn mid-plot.
            if (axisXMax <= axisXMin) return;
            double px1 = rect.Left + (from - axisXMin) / (axisXMax - axisXMin) * rect.Width;
            double px2 = rect.Left + (to - axisXMin) / (axisXMax - axisXMin) * rect.Width;
            if (Math.Abs(px2 - px1) < ES(4)) return;
            double py = rect.Top + rect.Height * 0.28;
            AddDoubleHeadedArrow(px1, py, px2, py, brush);
            if (!string.IsNullOrEmpty(label))
                AddText((px1 + px2) / 2 - ES(18), py - ES(18), label, accent);
        }
        else
        {
            // Arrow between two horizontal (Ψ amplitude) guides — drawn mid-plot.
            if (axisYMax <= axisYMin) return;
            double py1 = rect.Top + (1.0 - (from - axisYMin) / (axisYMax - axisYMin)) * rect.Height;
            double py2 = rect.Top + (1.0 - (to - axisYMin) / (axisYMax - axisYMin)) * rect.Height;
            if (Math.Abs(py2 - py1) < ES(4)) return;
            double px = rect.Left + rect.Width * 0.72;
            AddDoubleHeadedArrow(px, py1, px, py2, brush);
            if (!string.IsNullOrEmpty(label))
                AddText(px + ES(6), (py1 + py2) / 2 - ES(8), label, accent);
        }
    }

    private void AddDoubleHeadedArrow(double x1, double y1, double x2, double y2, Brush brush)
    {
        PlotCanvas.Children.Add(new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = brush,
            StrokeThickness = ES(2.25),
            IsHitTestVisible = false,
            Tag = DataLineTag,
        });

        AddArrowHeadAt(x2, y2, x2 - x1, y2 - y1, brush);
        AddArrowHeadAt(x1, y1, x1 - x2, y1 - y2, brush);
    }

    private void AddArrowHeadAt(double tipX, double tipY, double dirX, double dirY, Brush brush)
    {
        double len = Math.Sqrt(dirX * dirX + dirY * dirY);
        if (len < 1e-6) return;
        double ux = dirX / len;
        double uy = dirY / len;
        double size = ES(8);
        double bx = tipX - ux * size;
        double by = tipY - uy * size;
        double px = -uy;
        double py = ux;

        var poly = new Polygon
        {
            Fill = brush,
            IsHitTestVisible = false,
            Points =
            [
                new Point(tipX, tipY),
                new Point(bx + px * size * 0.55, by + py * size * 0.55),
                new Point(bx - px * size * 0.55, by - py * size * 0.55),
            ],
        };
        PlotCanvas.Children.Add(poly);
    }

    // ==================================================================
    // Name axis (opt-in): names in place of numbers along X
    // ==================================================================

    /// <summary>
    /// X positions that carry a name in place of a number (sample names along the axis). While any is set, the X axis
    /// has a gridline, a tick and the name at each of them and no numbers, and unzoomed it runs half a step past the
    /// first and the last name. Names that do not fit side by side are slanted and long ones are shortened in the
    /// middle; where the positions are closer than a line of text, only every second (third, ...) name is written.
    /// The hover readout and Copy Data give the name as well. Set before <see cref="SetSeriesAndRedraw"/>; empty (the
    /// default) leaves the numeric axis.
    /// </summary>
    public List<(double X, string Name)> XNames { get; } = new();

    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    /// <summary>One tick of the name axis being drawn: its position (drawn units) and its name, on the canvas and as
    /// laid out; neither where the name is left out (too close to its neighbors).</summary>
    private readonly record struct NameTick(double X, TextBlock? Text, NameAxisLayout.Label? Label);

    private List<NameTick>? _nameTicks;   // the name axis of the frame being drawn; null = a numeric axis
    private bool _namesSlanted;
    private double _xLabelDepth;          // what the names need under the frame (canvas pixels); 0 = one line of values

    /// <summary>The named positions in drawn units, ascending, and the smallest step between two of them (1 for a
    /// single name); false when no position is named.</summary>
    private bool TryNamePositions(out List<(double X, string Name)> at, out double step)
    {
        at = new List<(double X, string Name)>();
        step = 1;
        foreach (var (x, name) in XNames)
        {
            double v = TX(x);
            if (double.IsFinite(v)) at.Add((v, name ?? string.Empty));
        }

        if (at.Count == 0) return false;
        at.Sort((a, b) => a.X.CompareTo(b.X));
        double smallest = double.PositiveInfinity;
        for (int i = 1; i < at.Count; i++)
        {
            double gap = at[i].X - at[i - 1].X;
            if (gap > 0) smallest = Math.Min(smallest, gap);
        }

        if (double.IsFinite(smallest)) step = smallest;
        return true;
    }

    /// <summary>The X range a name axis shows unzoomed (drawn units): half a step past the first and the last name.</summary>
    private AxisSpan? NameAxisSpan()
        => TryNamePositions(out var at, out double step) ? new AxisSpan(at[0].X - step / 2, at[^1].X + step / 2) : null;

    /// <summary>The name at real X on a name axis: the nearest named position's, within half a step of it; else null.</summary>
    private string? XNameAt(double realX)
    {
        double v = TX(realX);
        if (!double.IsFinite(v) || !TryNamePositions(out var at, out double step)) return null;
        var nearest = at.MinBy(n => Math.Abs(n.X - v));
        return Math.Abs(nearest.X - v) <= step / 2 ? nearest.Name : null;
    }

    /// <summary>
    /// Puts the names of the X range about to be drawn (drawn units) on the canvas, laid out by
    /// <see cref="NameAxisLayout"/> but not yet placed, and sets the depth they need under the frame, which
    /// <see cref="PlotArea"/> reserves from then on. The frame's left edge and width, all the layout needs of the
    /// frame, do not depend on that depth.
    /// </summary>
    private void LayOutNameAxis(double xmin, double xmax, bool dual, Color textColor)
    {
        _nameTicks = null;
        _xLabelDepth = 0;
        if (!TryNamePositions(out var at, out _)) return;

        var side = PlotArea(dual);
        var shown = at.FindAll(n => n.X >= xmin && n.X <= xmax);
        var ticks = new List<NameTick>(shown.Count);
        _nameTicks = ticks;
        if (shown.Count == 0) return;   // a zoom between two names

        // Text is measured on the canvas, where it has the plot's font.
        var probe = AddText(0, 0, string.Empty, textColor);
        (double Width, double Height) Measure(string text)
        {
            probe.Text = text;
            probe.Measure(Unbounded);
            return (probe.DesiredSize.Width, probe.DesiredSize.Height);
        }

        var fit = NameAxisLayout.Fit(shown.ConvertAll(n => n.Name), shown.ConvertAll(n => CanvasX(side, n.X, xmin, xmax)),
            side.Width, Math.Max(100, PlotCanvas.ActualHeight), _exportMode ? _exportScale : 1, Measure);
        PlotCanvas.Children.Remove(probe);

        _namesSlanted = fit.Slanted;
        _xLabelDepth = fit.Depth;
        for (int i = 0; i < shown.Count; i++)
        {
            TextBlock? text = null;
            if (fit.Labels[i] is { } label)
            {
                text = AddText(0, 0, label.Text, textColor);
                // A shortened name shows whole when the pointer rests on it.
                if (!_exportMode && label.Text != shown[i].Name) ToolTipService.SetToolTip(text, shown[i].Name);
            }

            ticks.Add(new NameTick(shown[i].X, text, fit.Labels[i]));
        }
    }

    /// <summary>Puts one name of the name axis under its tick, where <see cref="NameAxisLayout.Place"/> says: centered
    /// on it, or slanted with the end of the text under the tick. (The SVG export reads the turning point back.)</summary>
    private void PlaceName(NameTick tick, double px, FrameBox r)
    {
        if (tick.Text is not { } text || tick.Label is not { } label) return;   // left out: too close to its neighbors
        var (left, top, pivotX, pivotY) = NameAxisLayout.Place(label, px, r.Bottom, _namesSlanted, _exportMode ? _exportScale : 1);
        Canvas.SetLeft(text, left);
        Canvas.SetTop(text, top);
        if (_namesSlanted)
            text.RenderTransform = new RotateTransform { Angle = -NameAxisLayout.SlantDegrees, CenterX = pivotX, CenterY = pivotY };
    }

    private void DrawAxesAligned(
        double xmin, double xmax, double xTick,
        double ymin1, double ymax1, double y1Tick,
        double ymin2, double ymax2,
        bool hasSecondary,
        FrameBox r,
        Color gridColor, Color axisColor, Color textColor)
    {
        var gridPen = new SolidColorBrush(gridColor);
        var framePen = new SolidColorBrush(axisColor);
        double hairline = ES(1);

        // Left-axis rows: the tick values, or just both ends when the step yields fewer than two.
        var rowValues = TickSequence(ymin1, ymax1, y1Tick).ToList();
        double rowStep = y1Tick;
        if (rowValues.Count < 2)
        {
            rowValues = [ymin1, ymax1];
            rowStep = ymax1 - ymin1;
        }

        var rowPx = rowValues.ConvertAll(v => CanvasY(r, v, ymin1, ymax1));
        // A name axis has its ticks at the names, a numeric one on the increments.
        var nameTicks = _nameTicks;
        var colValues = nameTicks is null ? TickSequence(xmin, xmax, xTick).ToList() : nameTicks.ConvertAll(n => n.X);
        var colPx = colValues.ConvertAll(v => CanvasX(r, v, xmin, xmax));

        // Automatic right-axis values ride the left rows; a usable manual increment gives them their own positions.
        double inc2 = Y2TickIncrement;
        bool rightOnRows = !(inc2 > 0);
        bool rightOwnTicks = inc2 > 0 && ymax2 > ymin2 && (ymax2 - ymin2) / inc2 <= 500;
        double firstRight = Math.Ceiling(ymin2 / inc2) * inc2;
        // Values riding the left rows are the right axis's values at those heights (the rows need not reach the top of
        // the axis); label precision comes from their spacing in right-axis units.
        double span1 = ymax1 - ymin1;
        double rightPerLeft = span1 > 0 ? (ymax2 - ymin2) / span1 : 0;
        double rowStep2 = TwoFigures(rowStep * rightPerLeft);

        // Horizontal gridlines. Their values sit just above the line: left ones right-aligned 11 px before the
        // frame, right ones left-aligned 11 px past it.
        double lift = ES(13), gap = ES(11);
        for (int i = 0; i < rowValues.Count; i++)
        {
            double py = rowPx[i];
            AddStroke(gridPen, hairline, r.Left, py, r.Right, py);
            var leftValue = AddText(0, py - lift, FmtY1(rowValues[i], rowStep), textColor);
            leftValue.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(leftValue, r.Left - gap - leftValue.DesiredSize.Width);
            if (hasSecondary && rightOnRows)
            {
                double v2 = ymin2 + (rowValues[i] - ymin1) * rightPerLeft;
                AddText(r.Right + gap, py - lift, FmtY2(v2, rowStep2), textColor);
            }
        }

        if (hasSecondary && rightOwnTicks)
        {
            foreach (double v in TickSequence(firstRight, ymax2, inc2))
                AddText(r.Right + gap, CanvasY(r, v, ymin2, ymax2) - lift, FmtY2(v, inc2), textColor);
        }

        // Vertical gridlines; X values are centered on their ticks (the corner is kept clear by lifting the Y values).
        double xValueTop = r.Bottom + ES(4);
        for (int i = 0; i < colValues.Count; i++)
        {
            double px = colPx[i];
            AddStroke(gridPen, hairline, px, r.Top, px, r.Bottom);
            if (nameTicks is not null)
            {
                PlaceName(nameTicks[i], px, r);
                continue;
            }

            var xValue = AddText(0, xValueTop, FmtX(colValues[i], xTick), textColor);
            xValue.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(xValue, px - xValue.DesiredSize.Width / 2);
        }

        var outline = new Rectangle
        {
            Width = r.Width,
            Height = r.Height,
            Stroke = framePen,
            StrokeThickness = hairline,
            Fill = new SolidColorBrush(Colors.Transparent),
        };
        PlotCanvas.Children.Add(outline.Positioned(r.Left, r.Top));

        // Tick marks inside the frame: 6 px majors on the increments, 3.5 px minors halfway between.
        const double Major = 6, Minor = 3.5;
        void BottomMark(double px, double len) => AddStroke(framePen, hairline, px, r.Bottom - ES(len), px, r.Bottom);
        void LeftMark(double py, double len) => AddStroke(framePen, hairline, r.Left, py, r.Left + ES(len), py);
        void RightMark(double py, double len) => AddStroke(framePen, hairline, r.Right - ES(len), py, r.Right, py);

        var look = Appearance;
        if (look.XMajorTicks)
        {
            foreach (double px in colPx) BottomMark(px, Major);
        }

        if (look.XMinorTicks && xTick > 0 && nameTicks is null)
        {
            foreach (double v in TickSequence(xmin + xTick / 2, xmax, xTick)) BottomMark(CanvasX(r, v, xmin, xmax), Minor);
        }

        if (look.Y1MajorTicks)
        {
            foreach (double py in rowPx) LeftMark(py, Major);
        }

        if (look.Y1MinorTicks && y1Tick > 0)
        {
            foreach (double v in TickSequence(ymin1 + y1Tick / 2, ymax1, y1Tick)) LeftMark(CanvasY(r, v, ymin1, ymax1), Minor);
        }

        if (!hasSecondary || !(look.Y2MajorTicks || look.Y2MinorTicks)) return;

        if (rightOwnTicks)
        {
            if (look.Y2MajorTicks)
            {
                foreach (double v in TickSequence(firstRight, ymax2, inc2)) RightMark(CanvasY(r, v, ymin2, ymax2), Major);
            }

            if (look.Y2MinorTicks)
            {
                foreach (double v in TickSequence(firstRight - inc2 / 2, ymax2, inc2))
                {
                    if (v >= ymin2) RightMark(CanvasY(r, v, ymin2, ymax2), Minor);
                }
            }
        }
        else
        {
            // The right values share the left rows, so their ticks do too.
            if (look.Y2MajorTicks)
            {
                foreach (double py in rowPx) RightMark(py, Major);
            }

            if (look.Y2MinorTicks)
            {
                for (int i = 1; i < rowPx.Count; i++) RightMark((rowPx[i - 1] + rowPx[i]) / 2, Minor);
            }
        }
    }

    private void AddStroke(Brush pen, double thickness, double x1, double y1, double x2, double y2)
        => PlotCanvas.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = pen, StrokeThickness = thickness });

    // Canvas positions travel through Point (single precision), so axis rows and columns are rounded the same way.
    private static double CanvasX(FrameBox f, double v, double lo, double hi) => new Point(f.PxX(v, lo, hi), 0).X;

    private static double CanvasY(FrameBox f, double v, double lo, double hi) => new Point(0, f.PxY(v, lo, hi)).Y;

    private void DrawSeries(
        PlotSeries s, FrameBox r,
        double xmin, double xmax,
        double ymin1, double ymax1,
        double ymin2, double ymax2,
        string yAxisId)
    {
        bool onRight = IsSecondary(yAxisId);
        double lo = onRight ? ymin2 : ymin1, hi = onRight ? ymax2 : ymax1;
        var trace = ProjectInRange(s, onRight, r, xmin, xmax, lo, hi);

        if (trace.Count > 1)
        {
            Color ink = ExportSafe(EffectiveColor(s));
            if (s.FillOpacity > 0 && s.FillToY != null)
            {
                if (BandBetween(s, ink, onRight, r, xmin, xmax, lo, hi) is { } band) PlotCanvas.Children.Add(band);
            }
            else if (s.FillOpacity > 0) PlotCanvas.Children.Add(AreaUnder(trace, ink, s.FillOpacity, onRight, r, xmin, xmax, lo, hi));
            if (s.Thickness > 0) PlotCanvas.Children.Add(TraceLine(s, ink, trace, r));
        }

        DrawErrorBars(s, r, xmin, xmax, lo, hi, onRight);
    }

    /// <summary>The series' finite points inside [xmin, xmax], in canvas coordinates and data order.</summary>
    private List<Point> ProjectInRange(PlotSeries s, bool onRight, FrameBox r, double xmin, double xmax, double ylo, double yhi)
    {
        var points = new List<Point>();
        int count = Math.Min(s.X.Length, s.Y.Length);
        for (int i = 0; i < count; i++)
        {
            double x = TX(s.X[i]), y = TYa(s.Y[i], onRight);
            if (!double.IsFinite(x) || !double.IsFinite(y) || x < xmin || x > xmax) continue;
            points.Add(ToCanvas(x, y, xmin, xmax, ylo, yhi, r));
        }

        return points;
    }

    private Polyline TraceLine(PlotSeries s, Color ink, List<Point> trace, FrameBox r)
    {
        var line = new Polyline
        {
            Stroke = new SolidColorBrush(ink),
            StrokeThickness = ES(s.Thickness),
            // Round joins: a miter join spikes at every reversal of a dense trace (thousands of points in a few
            // pixels, e.g. a long dynamic run), turning a smooth curve into a thick ragged band.
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false,
            Clip = FrameClip(r),
        };
        if (DashArrayFor(s) is { } dashes) line.StrokeDashArray = dashes;
        foreach (var p in trace) line.Points.Add(p);
        return line;
    }

    /// <summary>The shaded area between the trace and y = 0, or the axis bottom when zero is off the (log) scale.</summary>
    private Polygon AreaUnder(List<Point> trace, Color ink, double opacity, bool onRight, FrameBox r,
        double xmin, double xmax, double lo, double hi)
    {
        double zero = TYa(0, onRight);
        double baseline = ToCanvas(xmin, Pin(double.IsFinite(zero) ? zero : lo, lo, hi), xmin, xmax, lo, hi, r).Y;
        byte alpha = (byte)Math.Round(255 * Math.Clamp(opacity, 0, 1));
        var area = new Polygon
        {
            Fill = new SolidColorBrush(Color.FromArgb(alpha, ink.R, ink.G, ink.B)),
            IsHitTestVisible = false,
            Clip = FrameClip(r),
        };
        area.Points.Add(new Point(trace[0].X, baseline));
        foreach (var p in trace) area.Points.Add(p);
        area.Points.Add(new Point(trace[^1].X, baseline));
        return area;
    }

    /// <summary>The shaded band between the series' Y and its <see cref="PlotSeries.FillToY"/> edge: the upper edge
    /// left to right, then the lower edge back. Null when fewer than two points have both edges in view.</summary>
    private Polygon? BandBetween(PlotSeries s, Color ink, bool onRight, FrameBox r, double xmin, double xmax, double lo, double hi)
    {
        var top = new List<Point>();
        var bottom = new List<Point>();
        int count = Math.Min(Math.Min(s.X.Length, s.Y.Length), s.FillToY!.Length);
        for (int i = 0; i < count; i++)
        {
            double x = TX(s.X[i]), y0 = TYa(s.Y[i], onRight), y1 = TYa(s.FillToY[i], onRight);
            if (!double.IsFinite(x) || !double.IsFinite(y0) || !double.IsFinite(y1) || x < xmin || x > xmax) continue;
            top.Add(ToCanvas(x, y0, xmin, xmax, lo, hi, r));
            bottom.Add(ToCanvas(x, y1, xmin, xmax, lo, hi, r));
        }

        if (top.Count < 2) return null;
        byte alpha = (byte)Math.Round(255 * Math.Clamp(s.FillOpacity, 0, 1));
        var band = new Polygon
        {
            Fill = new SolidColorBrush(Color.FromArgb(alpha, ink.R, ink.G, ink.B)),
            IsHitTestVisible = false,
            Clip = FrameClip(r),
        };
        foreach (var p in top) band.Points.Add(p);
        for (int i = bottom.Count - 1; i >= 0; i--) band.Points.Add(bottom[i]);
        return band;
    }

    private static RectangleGeometry FrameClip(FrameBox r) => new() { Rect = new Rect(r.Left, r.Top, r.Width, r.Height) };

    /// <summary>Compact dash pattern for the 24-px legend swatch (same style, tighter rhythm).</summary>
    private static DoubleCollection? LegendDashFor(PlotSeries s)
    {
        var style = s.LineStyle != PlotLineStyle.Solid ? s.LineStyle
            : s.IsDashed ? PlotLineStyle.ShortDash : PlotLineStyle.Solid;
        return style switch
        {
            PlotLineStyle.Dash => new DoubleCollection { 2, 1.5 },
            PlotLineStyle.ShortDash => new DoubleCollection { 1.4, 1.1 },
            PlotLineStyle.Dot => new DoubleCollection { 0.8, 1.2 },
            PlotLineStyle.DashDot => new DoubleCollection { 2, 1, 0.8, 1 },
            _ => null,
        };
    }

    /// <summary>The stroke dash pattern (units of stroke thickness); null = solid. A legacy
    /// <see cref="PlotSeries.IsDashed"/> (model overlays) maps to the short dash.</summary>
    private static DoubleCollection? DashArrayFor(PlotSeries s)
    {
        var style = s.LineStyle != PlotLineStyle.Solid ? s.LineStyle
            : s.IsDashed ? PlotLineStyle.ShortDash : PlotLineStyle.Solid;
        return style switch
        {
            PlotLineStyle.Dash => new DoubleCollection { 6, 4 },
            PlotLineStyle.ShortDash => new DoubleCollection { 2.5, 2 },
            PlotLineStyle.Dot => new DoubleCollection { 1, 2.5 },
            PlotLineStyle.DashDot => new DoubleCollection { 5, 2.5, 1, 2.5 },
            _ => null,
        };
    }

    /// <summary>Capped ±1σ bars for a series that carries YError (thinned to about 1,500 bars).</summary>
    private void DrawErrorBars(PlotSeries s, FrameBox r, double xmin, double xmax, double ymin, double ymax, bool secondary)
    {
        if (s.YError is not { } sigma) return;

        var tint = ExportSafe(EffectiveColor(s));
        var pen = new SolidColorBrush(Color.FromArgb(200, tint.R, tint.G, tint.B));
        double width = ES(1), capHalf = ES(3);

        void Bar(double x1, double y1, double x2, double y2) => PlotCanvas.Children.Add(new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = pen,
            StrokeThickness = width,
            IsHitTestVisible = false,
            Tag = DataLineTag,
        });

        int count = Math.Min(Math.Min(s.X.Length, s.Y.Length), sigma.Length);
        int every = Math.Max(1, count / 1500);
        for (int i = 0; i < count; i += every)
        {
            double e = sigma[i];
            if (!double.IsFinite(e) || e <= 0) continue;
            double x = TX(s.X[i]);
            if (!double.IsFinite(x) || x < xmin || x > xmax) continue;
            double yDown = TYa(s.Y[i] - e, secondary), yUp = TYa(s.Y[i] + e, secondary);
            if (!double.IsFinite(yDown) || !double.IsFinite(yUp)) continue;

            var a = ToCanvas(x, yDown, xmin, xmax, ymin, ymax, r);
            var b = ToCanvas(x, yUp, xmin, xmax, ymin, ymax, r);
            double top = Math.Max(r.Top, Math.Min(a.Y, b.Y));
            double bottom = Math.Min(r.Bottom, Math.Max(a.Y, b.Y));
            if (bottom <= top || a.X < r.Left || a.X > r.Right) continue;

            Bar(a.X, top, a.X, bottom);
            Bar(a.X - capHalf, top, a.X + capHalf, top);
            Bar(a.X - capHalf, bottom, a.X + capHalf, bottom);
        }
    }

    /// <summary>Tag of the Path that holds a series' scatter markers (read back by the SVG export).</summary>
    private const string MarkerPathTag = "ScatterMarkers";

    /// <summary>Tag of the Lines that are data (error bars, reference lines, match arrows), unlike the grid and frame:
    /// the exported legend keeps clear of them.</summary>
    private const string DataLineTag = "DataLine";

    private void DrawScatterPoints(
        PlotSeries s, FrameBox r,
        double xmin, double xmax,
        double ymin1, double ymax1,
        double ymin2, double ymax2,
        string yAxisId)
    {
        bool onRight = IsSecondary(yAxisId);
        double lo = onRight ? ymin2 : ymin1, hi = onRight ? ymax2 : ymax1;
        var ink = new SolidColorBrush(ExportSafe(EffectiveColor(s)));

        // Every marker of the series goes into one Path: thousands of Ellipse elements (8 curves × 1,400 points)
        // take seconds to build and lay out per redraw. A marker on the same half-pixel as an earlier one would be
        // hidden beneath it, so it is left out.
        double radius = ES(s.MarkerSize) / 2;
        var dots = new GeometryGroup { FillRule = FillRule.Nonzero };   // overlapping circles stay filled
        var taken = new HashSet<long>();
        foreach (var p in ProjectInRange(s, onRight, r, xmin, xmax, lo, hi))
        {
            // Points above or below a pinned Y range stay off the margins and the axis values; edge markers stay whole.
            if (p.Y < r.Top - 0.5 || p.Y > r.Bottom + 0.5) continue;
            if (taken.Add(HalfPixelKey(p))) dots.Children.Add(new EllipseGeometry { Center = p, RadiusX = radius, RadiusY = radius });
        }

        if (dots.Children.Count > 0)
        {
            PlotCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = dots,
                Stroke = ink,
                StrokeThickness = s.IsOutline ? ES(2.0) : 0,
                Fill = s.IsOutline ? null : ink,
                IsHitTestVisible = false,
                Tag = MarkerPathTag,
            });
        }

        DrawErrorBars(s, r, xmin, xmax, lo, hi, onRight);
    }

    private static long HalfPixelKey(Point p) => ((long)Math.Round(p.X * 2) << 32) ^ (uint)(int)Math.Round(p.Y * 2);

    // ==================================================================
    // Cursors: hover readout (crosshair + data coordinates) and a
    // draggable cursor pair with a delta readout.
    // ==================================================================

    /// <summary>0 = off, 1 = hover readout, 2 = draggable cursor pair.</summary>
    public int CursorMode
    {
        get => _cursorMode;
        set
        {
            if (_cursorMode == value) return;
            _cursorMode = value;
            HideHover();
            Redraw();
        }
    }

    private double CursorPx(double realX)
    {
        if (!double.IsFinite(realX) || !double.IsFinite(_shownX.Lo)
            || !double.IsFinite(_shownX.Hi) || _shownX.Hi <= _shownX.Lo)
        {
            return double.NaN;
        }

        var r = PlotArea(_hasSecondaryDrawn);
        double t = (TX(realX) - _shownX.Lo) / (_shownX.Hi - _shownX.Lo);
        return r.Left + t * r.Width;
    }

    private void DrawCursors(FrameBox r, Color axisColor, Color textColor)
    {
        _cursLine1 = _cursLine2 = null;
        _cursReadout = null;
        if (_cursorMode != 2) return;

        var (vlo, vhi) = VisibleXRange;
        if (!double.IsFinite(vlo) || !double.IsFinite(vhi) || vhi <= vlo) return;
        if (!double.IsFinite(_cursX1) || _cursX1 < vlo || _cursX1 > vhi) _cursX1 = vlo + (vhi - vlo) / 3;
        if (!double.IsFinite(_cursX2) || _cursX2 < vlo || _cursX2 > vhi) _cursX2 = vlo + 2 * (vhi - vlo) / 3;

        Line MakeCursorLine()
        {
            var ln = new Line
            {
                Y1 = r.Top,
                Y2 = r.Bottom,
                Stroke = new SolidColorBrush(axisColor),
                StrokeThickness = ES(1.4),
                StrokeDashArray = new DoubleCollection { 4, 3 },
            };
            PlotCanvas.Children.Add(ln);
            Canvas.SetZIndex(ln, 9000);
            return ln;
        }

        _cursLine1 = MakeCursorLine();
        _cursLine2 = MakeCursorLine();

        _cursReadout = new TextBlock { FontSize = ES(11.5), Foreground = new SolidColorBrush(textColor) };
        if (_exportMode) _cursReadout.FontFamily = ExportFont;
        var box = new Border
        {
            Background = ReadoutBackground(),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 128, 128, 128)),
            BorderThickness = new Thickness(ES(1)),
            CornerRadius = new CornerRadius(ES(4)),
            Padding = new Thickness(ES(8), ES(4), ES(8), ES(4)),
            Child = _cursReadout,
            IsHitTestVisible = false,
        };
        PlotCanvas.Children.Add(box);
        Canvas.SetLeft(box, r.Left + ES(8));
        Canvas.SetTop(box, r.Top + ES(8));
        Canvas.SetZIndex(box, 9001);
        UpdateCursorVisuals();
    }

    private void UpdateCursorVisuals()
    {
        if (_cursLine1 is null || _cursLine2 is null || _cursReadout is null) return;

        double p1 = CursorPx(_cursX1), p2 = CursorPx(_cursX2);
        _cursLine1.X1 = _cursLine1.X2 = p1;
        _cursLine2.X1 = _cursLine2.X2 = p2;

        double d1 = DisplayX(_cursX1), d2 = DisplayX(_cursX2);
        string text = $"x1 = {d1:0.###}    x2 = {d2:0.###}    Δx = {d2 - d1:0.###}";
        if (SampleFirstPrimary(_cursX1) is { } y1 && SampleFirstPrimary(_cursX2) is { } y2)
            text += $"\ny1 = {y1:0.####}    y2 = {y2:0.####}    Δy = {y2 - y1:0.####}";
        _cursReadout.Text = text;
    }

    /// <summary>The readout boxes' backdrop: light behind the dark text of the Light theme and of exports, dark otherwise.</summary>
    private SolidColorBrush ReadoutBackground() => new(_exportMode || ActualTheme == ElementTheme.Light
        ? Color.FromArgb(235, 255, 255, 255)
        : Color.FromArgb(170, 32, 32, 32));

    /// <summary>The nearest data point's Y on the first primary-axis series.</summary>
    private double? SampleFirstPrimary(double xReal)
    {
        var s = Series?.FirstOrDefault(q => !IsSecondary(q.YAxisId) && q.X.Length > 0 && q.Y.Length > 0);
        if (s is null) return null;

        int best = -1;
        double bestDist = double.PositiveInfinity;
        int n = Math.Min(s.X.Length, s.Y.Length);
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(s.X[i]) || !double.IsFinite(s.Y[i])) continue;
            double d = Math.Abs(s.X[i] - xReal);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }

        return best >= 0 ? s.Y[best] : null;
    }

    private void UpdateHoverReadout(Point pos)
    {
        var r = PlotArea(_hasSecondaryDrawn);
        if (pos.X < r.Left || pos.X > r.Right || pos.Y < r.Top || pos.Y > r.Bottom
            || !TryGetDataAt(pos, out double dx, out double dy))
        {
            HideHover();
            return;
        }

        if (_hoverV is null || !PlotCanvas.Children.Contains(_hoverV))
        {
            var (_, axisColor, textColor) = GetThemeColors();
            Line MakeHairline()
            {
                var ln = new Line
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(150, axisColor.R, axisColor.G, axisColor.B)),
                    StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 2, 2 },
                    IsHitTestVisible = false,
                };
                PlotCanvas.Children.Add(ln);
                Canvas.SetZIndex(ln, 9500);
                return ln;
            }

            _hoverV = MakeHairline();
            _hoverH = MakeHairline();
            _hoverText = new TextBlock { FontSize = 11.5, Foreground = new SolidColorBrush(textColor) };
            _hoverBox = new Border
            {
                Background = ReadoutBackground(),
                BorderBrush = new SolidColorBrush(Color.FromArgb(120, 128, 128, 128)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 3, 6, 3),
                Child = _hoverText,
                IsHitTestVisible = false,
            };
            PlotCanvas.Children.Add(_hoverBox);
            Canvas.SetZIndex(_hoverBox, 9501);
        }

        _hoverV!.X1 = _hoverV.X2 = pos.X;
        _hoverV.Y1 = r.Top;
        _hoverV.Y2 = r.Bottom;
        _hoverH!.X1 = r.Left;
        _hoverH.X2 = r.Right;
        _hoverH.Y1 = _hoverH.Y2 = pos.Y;
        // On a name axis the readout names the sample; a long name widens the box, which stays on the plot.
        _hoverText!.Text = (XNameAt(dx) ?? $"x = {DisplayX(dx):0.###}") + $"\ny = {dy:0.####}";
        _hoverBox!.Measure(Unbounded);
        double bx = Math.Max(0, Math.Min(pos.X + 14, r.Right - Math.Max(90, _hoverBox.DesiredSize.Width)));
        double by = Math.Min(pos.Y + 14, r.Bottom - 40);
        Canvas.SetLeft(_hoverBox!, bx);
        Canvas.SetTop(_hoverBox!, by);
    }

    private void HideHover()
    {
        foreach (var el in new UIElement?[] { _hoverV, _hoverH, _hoverBox })
        {
            if (el is not null && PlotCanvas.Children.Contains(el))
                PlotCanvas.Children.Remove(el);
        }

        _hoverV = _hoverH = null;
        _hoverBox = null;
        _hoverText = null;

        _hoverDwellActive = false;
        _hoverDwellTimer?.Stop();
        _hoverStickyTimer?.Stop();
    }

    // ---- Dwell-to-show hover readout (cursor mode 0) --------------------
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hoverDwellTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hoverStickyTimer;
    private bool _hoverDwellActive;
    private Point _lastHoverPos;

    private void HoverDwellMove(Point p)
    {
        double step = Math.Sqrt((p.X - _lastHoverPos.X) * (p.X - _lastHoverPos.X)
                              + (p.Y - _lastHoverPos.Y) * (p.Y - _lastHoverPos.Y));
        _lastHoverPos = p;

        if (_hoverDwellActive)
        {
            if (step > 40)
            {
                // A flick: the user has moved on — dismiss and re-arm the dwell.
                HideHover();
                _hoverDwellTimer?.Stop();
                _hoverDwellTimer?.Start();
            }
            else
            {
                // Track slow movement while engaged; stillness dismisses after the sticky window.
                UpdateHoverReadout(p);
                _hoverStickyTimer?.Stop();
                _hoverStickyTimer?.Start();
            }
        }
        else
        {
            _hoverDwellTimer?.Stop();
            _hoverDwellTimer?.Start();
        }
    }

    // ==================================================================
    // Annotations: shaded X bands behind the data, draggable text labels,
    // and small labeled point markers (peak labels).
    // ==================================================================

    private void DrawShadedRegions(FrameBox r, double xmin, double xmax, Color textColor)
    {
        foreach (var band in ShadedRegions)
        {
            double e0 = TX(band.X0), e1 = TX(band.X1);
            if (!double.IsFinite(e0) || !double.IsFinite(e1)) continue;
            // Ordered after the transform: an eV axis runs opposite to wavelength.
            double a = Math.Max(Math.Min(e0, e1), xmin);
            double b = Math.Min(Math.Max(e0, e1), xmax);
            if (b <= a || xmax <= xmin) continue;

            double left = r.PxX(a, xmin, xmax), right = r.PxX(b, xmin, xmax);
            Color? hatchColor = band.Hatched ? band.Color ?? Color.FromArgb(255, 70, 130, 200) : null;
            Color fill = hatchColor is { } hc ? Color.FromArgb(18, hc.R, hc.G, hc.B) : Color.FromArgb(30, 120, 160, 210);
            var shade = new Rectangle { Width = right - left, Height = r.Height, Fill = new SolidColorBrush(fill) }.Positioned(left, r.Top);
            OfferRemoval(shade, band);
            PlotCanvas.Children.Add(shade);

            if (hatchColor is { } hatch)
            {
                DrawHatch(left, right, r, hatch);
                if (!string.IsNullOrWhiteSpace(band.Label)) AddBandTitle(band.Label!, left, right, r, ExportSafe(hatch));
            }
            else if (!string.IsNullOrWhiteSpace(band.Label))
            {
                AddText(left + ES(4), r.Top + ES(2), band.Label!, textColor);
            }
        }
    }

    private void OfferRemoval(Rectangle shade, PlotShadedRegion band)
        => shade.RightTapped += (sender, e) =>
        {
            e.Handled = true;
            ShowRemoveMenu((FrameworkElement)sender, () =>
            {
                ShadedRegions.Remove(band);
                Redraw();
            });
        };

    /// <summary>A hatched band's label, centered over the band but kept inside the frame.</summary>
    private void AddBandTitle(string text, double left, double right, FrameBox r, Color color)
    {
        var title = AddText(0, r.Top + ES(2), text, color);
        title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = title.DesiredSize.Width;
        Canvas.SetLeft(title, Pin((left + right) / 2 - width / 2, r.Left + ES(2), r.Right - width - ES(2)));
    }

    /// <summary>Cross-hatch (both diagonals, clipped to the band) plus solid vertical lines at the band's edges. The
    /// label row at the top is left clear.</summary>
    private void DrawHatch(double px0, double px1, FrameBox r, Color c)
    {
        double top = r.Top + ES(18), w = px1 - px0, h = r.Bottom - top;
        if (h <= 0) return;
        var stroke = new SolidColorBrush(ExportSafe(Color.FromArgb(110, c.R, c.G, c.B)));
        var hatch = new Canvas
        {
            Width = w, Height = h, IsHitTestVisible = false,
            Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, w, h) },
        };
        double pitch = ES(7), weight = ES(1);
        for (double s = -h; s < w; s += pitch)
        {
            hatch.Children.Add(new Line { X1 = s, Y1 = h, X2 = s + h, Y2 = 0, Stroke = stroke, StrokeThickness = weight });
            hatch.Children.Add(new Line { X1 = s, Y1 = 0, X2 = s + h, Y2 = h, Stroke = stroke, StrokeThickness = weight });
        }

        Canvas.SetLeft(hatch, px0);
        Canvas.SetTop(hatch, top);
        PlotCanvas.Children.Add(hatch);

        var edge = new SolidColorBrush(ExportSafe(c));
        foreach (double x in new[] { px0, px1 })
            PlotCanvas.Children.Add(new Line
            {
                X1 = x, Y1 = top, X2 = x, Y2 = r.Bottom, Stroke = edge, StrokeThickness = ES(1.5), IsHitTestVisible = false,
            });
    }

    private void DrawTextAnnotations(FrameBox r, double xmin, double xmax, double ymin1, double ymax1, Color textColor)
    {
        foreach (var ann in TextAnnotations)
        {
            double ax = TX(ann.X), ay = TY1(ann.Y);
            if (!double.IsFinite(ax) || !double.IsFinite(ay) || xmax <= xmin || ymax1 <= ymin1) continue;
            var p = ToCanvas(ax, ay, xmin, xmax, ymin1, ymax1, r);
            var tb = new TextBlock
            {
                Text = ann.Text,
                FontSize = _exportMode ? 14 * _exportScale : 12.5,
                Foreground = new SolidColorBrush(textColor),
            };
            if (_exportMode) tb.FontFamily = ExportFont;
            Canvas.SetLeft(tb, p.X);
            Canvas.SetTop(tb, p.Y);
            Canvas.SetZIndex(tb, 8000);
            if (!_exportMode) WireAnnotationDrag(tb, ann);
            PlotCanvas.Children.Add(tb);
        }
    }

    private void WireAnnotationDrag(TextBlock tb, PlotTextAnnotation ann)
    {
        bool dragging = false;
        Point start = default;
        double ox = 0, oy = 0;
        ToolTipService.SetToolTip(tb, "Drag to move; right-click to remove");
        tb.PointerPressed += (_, e2) =>
        {
            dragging = true;
            start = e2.GetCurrentPoint(PlotCanvas).Position;
            ox = Canvas.GetLeft(tb);
            oy = Canvas.GetTop(tb);
            tb.CapturePointer(e2.Pointer);
            e2.Handled = true;
        };
        tb.PointerMoved += (_, e2) =>
        {
            if (!dragging) return;
            var p = e2.GetCurrentPoint(PlotCanvas).Position;
            Canvas.SetLeft(tb, ox + p.X - start.X);
            Canvas.SetTop(tb, oy + p.Y - start.Y);
            e2.Handled = true;
        };
        tb.PointerReleased += (_, e2) =>
        {
            if (!dragging) return;
            dragging = false;
            tb.ReleasePointerCapture(e2.Pointer);
            e2.Handled = true;

            // Bake the pixel position back into data coordinates.
            var r = PlotArea(_hasSecondaryDrawn);
            if (r.Width > 0 && r.Height > 0
                && _shownX.Hi > _shownX.Lo && _shownY1.Hi > _shownY1.Lo)
            {
                double tx = (Canvas.GetLeft(tb) - r.Left) / r.Width;
                double ty = 1 - (Canvas.GetTop(tb) - r.Top) / r.Height;
                ann.X = InvX(_shownX.Lo + tx * (_shownX.Hi - _shownX.Lo));
                ann.Y = InvY1(_shownY1.Lo + ty * (_shownY1.Hi - _shownY1.Lo));
            }
        };
        tb.RightTapped += (_, ev) =>
        {
            ev.Handled = true;
            ShowRemoveMenu(tb, () =>
            {
                TextAnnotations.Remove(ann);
                Redraw();
            });
        };
    }

    private void DrawPointAnnotations(FrameBox r, double xmin, double xmax,
        double ymin1, double ymax1, double ymin2, double ymax2, Color textColor)
    {
        foreach (var (px0, py0, label, axisId) in PointAnnotations)
        {
            bool sec = IsSecondary(axisId);
            double ax = TX(px0), ay = TYa(py0, sec);
            if (!double.IsFinite(ax) || !double.IsFinite(ay) || ax < xmin || ax > xmax || xmax <= xmin) continue;
            var p = ToCanvas(ax, ay, xmin, xmax, sec ? ymin2 : ymin1, sec ? ymax2 : ymax1, r);
            if (p.Y < r.Top || p.Y > r.Bottom) continue;

            var dot = new Ellipse { Width = ES(7), Height = ES(7), Fill = new SolidColorBrush(textColor) };
            Canvas.SetLeft(dot, p.X - ES(3.5));
            Canvas.SetTop(dot, p.Y - ES(3.5));
            Canvas.SetZIndex(dot, 7900);
            PlotCanvas.Children.Add(dot);

            var tb = new TextBlock
            {
                Text = label,
                FontSize = _exportMode ? 13 * _exportScale : 11.5,
                Foreground = new SolidColorBrush(textColor),
            };
            if (_exportMode) tb.FontFamily = ExportFont;
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(tb, Math.Max(r.Left, Math.Min(p.X - tb.DesiredSize.Width / 2, r.Right - tb.DesiredSize.Width)));
            Canvas.SetTop(tb, Math.Max(r.Top, p.Y - tb.DesiredSize.Height - ES(8)));
            Canvas.SetZIndex(tb, 7901);
            PlotCanvas.Children.Add(tb);
        }
    }

    private void ShowRemoveMenu(FrameworkElement anchor, Action remove)
    {
        var menu = new MenuFlyout();
        var item = new MenuFlyoutItem { Text = "Remove" };
        item.Click += (_, _) => remove();
        menu.Items.Add(item);
        menu.ShowAt(anchor);
    }

    private async Task AddTextAnnotationAsync()
    {
        if (XamlRoot is null) return;
        var box = new TextBox { PlaceholderText = "Annotation text", MinWidth = 260 };
        var dialog = new ContentDialog
        {
            Title = "Add annotation",
            Content = box,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await ShowEditorAsync(dialog) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(box.Text)) return;

        var (vlo, vhi) = VisibleXRange;
        double y = double.IsFinite(_shownY1.Lo) && double.IsFinite(_shownY1.Hi)
            ? InvY1(_shownY1.Lo + 0.62 * (_shownY1.Hi - _shownY1.Lo))
            : 0;
        TextAnnotations.Add(new PlotTextAnnotation
        {
            Text = box.Text.Trim(),
            X = double.IsFinite(vlo) && double.IsFinite(vhi) ? vlo + 0.4 * (vhi - vlo) : 0,
            Y = y,
        });
        Redraw();
    }

    private async Task AddShadedRegionAsync()
    {
        if (XamlRoot is null) return;
        // The boxes speak the axis's displayed units (eV when that axis is on); the region is stored in real units.
        var (vlo, vhi) = VisibleXRange;
        double dlo = Math.Min(DisplayX(vlo), DisplayX(vhi)), dhi = Math.Max(DisplayX(vlo), DisplayX(vhi));
        double span = double.IsFinite(dlo) && double.IsFinite(dhi) ? dhi - dlo : 1;
        var fromBox = new NumberBox { Header = "From (x)", Value = double.IsFinite(dlo) ? dlo + span / 3 : 0, MinWidth = 140 };
        var toBox = new NumberBox { Header = "To (x)", Value = double.IsFinite(dlo) ? dlo + 2 * span / 3 : 1, MinWidth = 140 };
        var labelBox = new TextBox { Header = "Label (optional)", MinWidth = 140 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(fromBox);
        panel.Children.Add(toBox);
        panel.Children.Add(labelBox);
        var dialog = new ContentDialog
        {
            Title = "Add shaded region",
            Content = panel,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await ShowEditorAsync(dialog) != ContentDialogResult.Primary) return;
        double x0 = DisplayX(fromBox.Value), x1 = DisplayX(toBox.Value);   // its own inverse: back to real units
        if (!double.IsFinite(x0) || !double.IsFinite(x1) || x0 == x1) return;

        ShadedRegions.Add(new PlotShadedRegion
        {
            X0 = Math.Min(x0, x1),
            X1 = Math.Max(x0, x1),
            Label = string.IsNullOrWhiteSpace(labelBox.Text) ? null : labelBox.Text.Trim(),
        });
        Redraw();
    }

    /// <summary>Adds a tick-styled label at (x, y) on the canvas and returns it (callers may re-position it once measured).</summary>
    private TextBlock AddText(double x, double y, string text, Color color)
    {
        var label = new TextBlock { Text = text, FontSize = ES(BaseTickFontSize), Foreground = new SolidColorBrush(color) };
        var family = ResolveFont(Appearance.FontFamilyName) ?? (_exportMode ? ExportFont : null);
        if (family is not null) label.FontFamily = family;
        PlotCanvas.Children.Add(label);
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        return label;
    }

    /// <summary>Tick-value font size before export scaling.</summary>
    private double BaseTickFontSize => Appearance.TickSize ?? (_exportMode ? ExportTickSize : 12);

    /// <summary>A message centered on the canvas in place of a plot (measured before it joins the canvas).</summary>
    private void DrawCenteredText(string text, Color color)
    {
        var message = new TextBlock { Text = text, Foreground = new SolidColorBrush(color), FontSize = 14 };
        message.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = message.DesiredSize;
        Canvas.SetLeft(message, (PlotCanvas.ActualWidth - size.Width) / 2);
        Canvas.SetTop(message, (PlotCanvas.ActualHeight - size.Height) / 2);
        PlotCanvas.Children.Add(message);
    }

    /// <summary>Nothing drawn may spill past the canvas edges.</summary>
    private void ApplyCanvasClip()
    {
        double width = Math.Max(0, PlotCanvas.ActualWidth), height = Math.Max(0, PlotCanvas.ActualHeight);
        PlotCanvas.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
    }

    /// <summary>The plot frame inside the canvas for the current size, export scale, tick font and legend placement,
    /// and for a name axis as it was last laid out.</summary>
    private FrameBox PlotArea(bool hasSecondary)
        => FrameWithin(PlotCanvas.ActualWidth, PlotCanvas.ActualHeight, _exportMode ? _exportScale : 1,
            hasSecondary, LegendOutsideReserve(), BaseTickFontSize, _xLabelDepth);

    private static FrameBox FrameWithin(double canvasWidth, double canvasHeight, double k, bool dual,
        double legendReserve, double tickFont, double xLabelDepth)
    {
        double left = InsetLeft * k;
        double top = InsetTop * k;
        double right = (dual ? InsetRightDual : InsetRight) * k + legendReserve;
        // The X values hang 4 px under the frame, so a larger tick font needs a deeper strip; the slanted names of a
        // name axis need the depth they were laid out with.
        double bottom = Math.Max(Math.Max(InsetBottomMin, Math.Ceiling(tickFont * 1.4) + 6) * k, xLabelDepth);
        double width = Math.Max(120, canvasWidth) - left - right;
        double height = Math.Max(100, canvasHeight) - top - bottom;
        return new FrameBox(left, top, Math.Max(10, width), Math.Max(10, height));
    }

    /// <summary>Width of the strip reserved right of the plot frame when the legend is parked
    /// outside (its measured width, or a sane fallback before first layout).</summary>
    private double LegendOutsideReserve()
    {
        if (!LegendOptions.OutsideRight || LegendBorder.Visibility != Visibility.Visible) return 0;
        double w = LegendBorder.ActualWidth;
        return (double.IsNaN(w) || w < 8 ? ES(140) : w) + ES(10);
    }

    /// <summary>
    /// The left or right Y range for the curves' points inside [xMin, xMax], padded 5 % each way; flat data opens to
    /// ±25 % of its level (0..1 when that level is zero). Finite pins replace either end; no data gives the fallback.
    /// The range always ascends: a pinned pair given high-to-low is swapped, and a single pin beyond the other end of
    /// the data keeps the data's span on its free side.
    /// </summary>
    private (double lo, double hi) VisibleYExtent(
        List<PlotSeries> series, double xMin, double xMax,
        double fallbackLo, double fallbackHi,
        double pinLo, double pinHi,
        Func<double, double> ty)
    {
        var (lo, hi) = (fallbackLo, fallbackHi);
        if (TrySpan(YValuesWithin(series, xMin, xMax, ty), out double a, out double b)) (lo, hi) = PaddedExtent(a, b);
        double span = hi - lo;
        bool pinnedLo = double.IsFinite(pinLo), pinnedHi = double.IsFinite(pinHi);
        if (pinnedLo && pinnedHi) return pinLo <= pinHi ? (pinLo, pinHi) : (pinHi, pinLo);
        if (pinnedLo) return (pinLo, pinLo < hi ? hi : pinLo + span);
        if (pinnedHi) return (pinHi > lo ? lo : pinHi - span, pinHi);
        return (lo, hi);
    }

    private IEnumerable<double> YValuesWithin(List<PlotSeries> series, double xMin, double xMax, Func<double, double> ty)
    {
        foreach (var s in series)
        {
            int count = Math.Min(s.X.Length, s.Y.Length);
            for (int i = 0; i < count; i++)
            {
                double x = TX(s.X[i]);
                if (x < xMin || x > xMax) continue;
                yield return ty(s.Y[i]);
                if (s.FillToY is { } other && i < other.Length) yield return ty(other[i]);   // a band's other edge
            }
        }
    }

    private static (double lo, double hi) PaddedExtent(double lo, double hi)
    {
        if (!(hi - lo < 1e-5))
        {
            double margin = (hi - lo) * 0.05;
            return (lo - margin, hi + margin);
        }

        // Constant data gets a plain human range rather than micro-decimal ticks; all zeros (k = 0) shows 0..1.
        double level = 0.5 * (lo + hi);
        if (Math.Abs(level) < 1e-5) return (0, 1);
        double half = Math.Max(Math.Abs(level) * 0.25, 1e-4);
        return (level - half, level + half);
    }

    private static Point ToCanvas(double x, double y, double xlo, double xhi, double ylo, double yhi, FrameBox f)
        => new(f.PxX(x, xlo, xhi), f.PxY(y, ylo, yhi));

    private static readonly (Color Grid, Color Axis, Color Text) DarkThemeInk =
        (Color.FromArgb(255, 60, 60, 60), Color.FromArgb(255, 95, 95, 95), Color.FromArgb(255, 200, 200, 200));

    private static readonly (Color Grid, Color Axis, Color Text) LightThemeInk =
        (Color.FromArgb(255, 214, 214, 214), Color.FromArgb(255, 160, 160, 160), Color.FromArgb(255, 80, 80, 80));

    /// <summary>Grid, frame and text colors: the theme's (or the export page's), with any Axis Options choices on top.</summary>
    private (Color grid, Color axis, Color text) GetThemeColors()
    {
        var look = Appearance;
        double gridFade = look.GridVisible ? Math.Clamp(look.GridOpacity, 0, 1) : 0;
        if (_exportMode)
        {
            // Exports keep custom styling; by default black text and a barely-there grid.
            Color grid = look.GridColor is { } chosen
                ? ScaleAlpha(chosen, gridFade)
                : Color.FromArgb(look.GridVisible ? (byte)26 : (byte)0, 0, 0, 0);
            return (grid, look.AxisColor ?? Color.FromArgb(255, 45, 45, 45), look.TextColor ?? Colors.Black);
        }

        var theme = ActualTheme != ElementTheme.Light ? DarkThemeInk : LightThemeInk;
        return (ScaleAlpha(look.GridColor ?? theme.Grid, gridFade), look.AxisColor ?? theme.Axis, look.TextColor ?? theme.Text);
    }

    private static Color ScaleAlpha(Color c, double factor) => Color.FromArgb((byte)(c.A * factor), c.R, c.G, c.B);

    private static bool IsSecondary(string? axisId) => "Secondary".Equals(axisId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Holds a value between two limits; the lower limit wins when they cross.</summary>
    private static double Pin(double value, double low, double high) => Math.Max(low, Math.Min(high, value));

    /// <summary>
    /// Rounds [min, max] outward to whole multiples of a 1-2-5 step chosen for about <paramref name="maxTicks"/> ticks.
    /// A range starting at or above zero never extends below it; a zero-width range is opened up first; unusable input
    /// gives 0..1 by 0.2.
    /// </summary>
    private static void NiceAxis(double min, double max, int maxTicks,
        out double niceMin, out double niceMax, out double tick)
    {
        (niceMin, niceMax, tick) = (0, 1, 0.2);
        if (maxTicks < 2 || !double.IsFinite(min) || !double.IsFinite(max)) return;

        double lo = Math.Min(min, max), hi = Math.Max(min, max);
        if (Math.Abs(hi - lo) < 1e-12) (lo, hi) = OpenFlatRange(lo, hi);

        double span = hi - lo;
        if (!(span > 0) || double.IsInfinity(span)) return;

        double rough = span / (maxTicks - 1);
        double step = SnapToSeries(rough > 0 && !double.IsInfinity(rough) ? rough : 1);
        double first = Math.Floor(lo / step) * step;
        double last = Math.Ceiling(hi / step) * step;
        if (lo >= 0 && first < 0) first = 0.0;

        if (double.IsFinite(first) && double.IsFinite(last) && last > first) (niceMin, niceMax, tick) = (first, last, step);
        else (niceMin, niceMax, tick) = (lo, hi, rough);
    }

    // A zero-width range opens by ±5 % of its level (at least ±0.001); a level at or above zero never opens below zero.
    private static (double lo, double hi) OpenFlatRange(double lo, double hi)
    {
        double level = 0.5 * (lo + hi);
        double half = Math.Max(1e-3, Math.Abs(level) * 0.05);
        if (lo >= 0 && Math.Abs(level) < 1e-12) return (0.0, half);
        double bottom = level - half;
        return (bottom < 0 && level >= 0 ? 0.0 : bottom, level + half);
    }

    /// <summary>The 1-2-5 series value for a rough step: its leading part, rounded to 1, 2, 5 or 10, times its decade.</summary>
    private static double SnapToSeries(double rough)
    {
        double decade = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        double lead = rough / decade;
        int multiple = lead <= 1.5 ? 1 : lead <= 3.5 ? 2 : lead <= 7 ? 5 : 10;
        return multiple * decade;
    }

    /// <summary>Compact-figure axis: the bounds go outward to a coarse 1-2-5 grid (about range / 12), then the span is
    /// cut into exactly four equal steps, so 368.15..943.11 becomes 350–950 by 150.</summary>
    private static void SmallAxis(double min, double max, out double lo, out double hi, out double step)
    {
        double range = max - min;
        if (!(range > 0) || double.IsInfinity(range))
        {
            NiceAxis(min, max, 5, out lo, out hi, out step);
            return;
        }

        double grid = SnapToSeries(range / 12);   // a 575 nm span snaps its ends to 50s
        lo = Math.Floor(min / grid) * grid;
        if (min >= 0 && lo < 0) lo = 0;
        hi = Math.Ceiling(max / grid) * grid;

        // Extend the top, one grid cell at a time, until the cell count is a multiple of four.
        long cells = Math.Max(1, (long)Math.Round((hi - lo) / grid));
        for (long missing = (4 - cells % 4) % 4; missing > 0; missing--) hi += grid;
        step = (hi - lo) / 4;
    }

    /// <summary>
    /// start, then repeated additions of <paramref name="step"/>, while within <paramref name="end"/> (plus a hair for
    /// rounding); capped at about 10,000 values in case the additions stall at large magnitudes. Nothing for an empty
    /// or unusable interval.
    /// </summary>
    private static IEnumerable<double> TickSequence(double start, double end, double step)
    {
        if (!(double.IsFinite(start) && double.IsFinite(end) && double.IsFinite(step) && step > 0 && end > start))
            yield break;

        // The allowance must stay tiny: half-step (minor tick) sequences land exactly on end + step / 2, and a
        // generous one adds a phantom tick past the end of the axis.
        double stop = end + step * 1e-6;
        int budget = (int)Math.Min(10000, (end - start) / step + 2);
        double v = start;
        for (int emitted = 0; emitted <= budget; emitted++, v += step)
        {
            if (!(v <= stop)) yield break;
            yield return v;
        }
    }

    /// <summary>The plot frame inside the canvas, with the data → pixel mappings (Y grows downward).</summary>
    private readonly struct FrameBox
    {
        public FrameBox(double left, double top, double width, double height)
        {
            Left = left;
            Top = top;
            Width = width;
            Height = height;
        }

        public double Left { get; }
        public double Top { get; }
        public double Width { get; }
        public double Height { get; }
        public double Right => Left + Width;
        public double Bottom => Top + Height;

        /// <summary>0 at the frame's left edge, 1 at its right edge.</summary>
        public double FractionX(double px) => (px - Left) / Width;

        public double PxX(double v, double lo, double hi) => Left + (v - lo) / (hi - lo) * Width;
        public double PxY(double v, double lo, double hi) => Top + (1.0 - (v - lo) / (hi - lo)) * Height;
    }
}

/// <summary>Stroke pattern of a line series.</summary>
public enum PlotLineStyle
{
    Solid,
    Dash,

    /// <summary>Between a dash and a dot — the default look for model curves.</summary>
    ShortDash,
    Dot,
    DashDot,
}

/// <summary>A draggable text annotation in primary-axis data coordinates.</summary>
public sealed class PlotTextAnnotation
{
    public string Text { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>A shaded X band drawn behind the data.</summary>
public sealed class PlotShadedRegion
{
    public double X0 { get; set; }
    public double X1 { get; set; }
    public string? Label { get; set; }

    /// <summary>Cross-hatched with solid vertical lines at both edges and the label centered above the band, instead
    /// of a flat fill with the label at the left edge.</summary>
    public bool Hatched { get; set; }

    /// <summary>Hatch, edge and label color (theme accent blue when null).</summary>
    public Color? Color { get; set; }
}

/// <summary>Legend styling and membership. Series whose name starts with "/" are always
/// excluded; the editor can additionally hide any series by name.</summary>
public sealed class PlotLegendOptions
{
    public double? FontSize { get; set; }
    public bool Horizontal { get; set; }

    /// <summary>True parks the legend OUTSIDE the plot frame: the frame shrinks to reserve a
    /// strip on the right and the legend sits there (still draggable).</summary>
    public bool OutsideRight { get; set; }

    /// <summary>Legend card fill; null = blend with the plot background (white in exports).</summary>
    public Color? BackgroundColor { get; set; }

    /// <summary>Legend outline; null = no outline.</summary>
    public Color? OutlineColor { get; set; }

    public HashSet<string> HiddenNames { get; } = new();
}

/// <summary>User-adjustable plot chrome (the Axis Options dialog; captured by Plot Studio styles).</summary>
public sealed class PlotAppearance
{
    /// <summary>Axis-title font size; null = default.</summary>
    public double? TitleSize { get; set; }

    /// <summary>Plot-title font size; null = axis-title size + 2.</summary>
    public double? PlotTitleSize { get; set; }

    /// <summary>Tick-value font size; null = default.</summary>
    public double? TickSize { get; set; }

    /// <summary>Font family for titles and tick values; null = theme default.</summary>
    public string? FontFamilyName { get; set; }

    /// <summary>Color for titles and tick values; null = theme default.</summary>
    public Color? TextColor { get; set; }

    public bool GridVisible { get; set; } = true;

    /// <summary>0..1 multiplier on the gridline alpha.</summary>
    public double GridOpacity { get; set; } = 1.0;

    /// <summary>Gridline color; null = theme default.</summary>
    public Color? GridColor { get; set; }

    /// <summary>"Plot lines": the frame outline, axis tick marks, and cursor lines — one color
    /// so they always change together; null = theme default.</summary>
    public Color? AxisColor { get; set; }

    // Tick MARKS (inside the frame): majors at the axis increment, minors halfway between.
    public bool XMajorTicks { get; set; }
    public bool XMinorTicks { get; set; }
    public bool Y1MajorTicks { get; set; }
    public bool Y1MinorTicks { get; set; }
    public bool Y2MajorTicks { get; set; }
    public bool Y2MinorTicks { get; set; }
}

/// <summary>One curve or marker set shown by <see cref="ScatterPlot"/>: matching X / Y arrays plus styling.</summary>
public sealed class PlotSeries
{
    public double[] X { get; set; } = [];
    public double[] Y { get; set; } = [];

    /// <summary>±1σ uncertainty per point, drawn as error bars; null for none.</summary>
    public double[]? YError { get; set; }

    public Color Color { get; set; } = Colors.DeepSkyBlue;

    /// <summary>Line width in pixels.</summary>
    public double Thickness { get; set; } = 2.0;

    /// <summary>Legend text; a leading "/" keeps the series out of the legend.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Older dashed flag; it still applies while <see cref="LineStyle"/> is Solid.</summary>
    public bool IsDashed { get; set; }

    public PlotLineStyle LineStyle { get; set; } = PlotLineStyle.Solid;

    /// <summary>Markers instead of a connected line.</summary>
    public bool IsScatter { get; set; }

    /// <summary>Hollow markers (ring only).</summary>
    public bool IsOutline { get; set; }

    /// <summary>Marker diameter in pixels.</summary>
    public double MarkerSize { get; set; } = 8.0;

    /// <summary>Opacity of the fill between a line series and zero (or the axis bottom when zero is off-scale), as used
    /// for the Signal Display's LED shapes; 0 = no fill.</summary>
    public double FillOpacity { get; set; }

    /// <summary>A range band: the fill (at <see cref="FillOpacity"/>) spans from <see cref="Y"/> to these values instead
    /// of to zero, point by point (same length as X). With <see cref="Thickness"/> 0 only the band is drawn. The axis
    /// range includes both edges.</summary>
    public double[]? FillToY { get; set; }

    /// <summary>"Primary" plots against the left axis, "Secondary" against the right one.</summary>
    public string YAxisId { get; set; } = "Primary";

    /// <summary>Channel label for the axis title (falls back to <see cref="Name"/>).</summary>
    public string? YAxisLabel { get; set; }
}

/// <summary>An off-screen figure for <see cref="ScatterPlot.RenderSvgAsync"/>: series, axis titles (null Y titles come
/// from the series' YAxisLabel), size in DIPs, text sizes, and an optional fixed X range.</summary>
public sealed class PlotRenderRequest
{
    public List<PlotSeries> Series { get; set; } = new();
    public string XTitle { get; set; } = string.Empty;
    public string? Y1Title { get; set; }
    public string? Y2Title { get; set; }
    public double Width { get; set; } = 720;
    public double Height { get; set; } = 360;
    public bool Legend { get; set; } = true;
    public double TickSize { get; set; } = 11.5;
    public double TitleSize { get; set; } = 13;
    public double LegendSize { get; set; } = 11;
    public (double Min, double Max)? XRange { get; set; }

    /// <summary>A labeled vertical reference line (e.g. the reported time point).</summary>
    public (double X, string Label)? XMarker { get; set; }
}

/// <summary>Payload for <see cref="ScatterPlot.LegendItemToggled"/>: a legend entry was clicked.</summary>
public sealed class LegendItemToggledEventArgs : EventArgs
{
    public LegendItemToggledEventArgs(string seriesName, bool willHide)
    {
        SeriesName = seriesName;
        WillHide = willHide;
    }

    /// <summary>Name of the series whose legend entry was clicked.</summary>
    public string SeriesName { get; }

    /// <summary>True when the click is about to hide the series, false when it is about to show it.</summary>
    public bool WillHide { get; }

    /// <summary>Set to true to suppress the control's built-in Hidden toggle (the host will manage
    /// visibility and redraw).</summary>
    public bool Handled { get; set; }
}

/// <summary>Payload for <see cref="ScatterPlot.ContextMenuOpening"/>: the menu (standard items already built) and the
/// data coordinates that were right-clicked.</summary>
public sealed class PlotContextMenuEventArgs : EventArgs
{
    public PlotContextMenuEventArgs(MenuFlyout menu, double dataX, double dataY)
    {
        Menu = menu;
        DataX = dataX;
        DataY = dataY;
    }

    public MenuFlyout Menu { get; }

    /// <summary>Right-clicked data X (NaN when the menu opened without a right-click, e.g. from the keyboard).</summary>
    public double DataX { get; }

    /// <summary>Right-clicked data Y on the primary axis (NaN like <see cref="DataX"/>).</summary>
    public double DataY { get; }
}

internal static class ShapeExtensions
{
    public static T Positioned<T>(this T shape, double left, double top) where T : Microsoft.UI.Xaml.Shapes.Shape
    {
        Canvas.SetLeft(shape, left);
        Canvas.SetTop(shape, top);
        return shape;
    }
}
