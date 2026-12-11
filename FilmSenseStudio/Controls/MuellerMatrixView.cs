#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FilmSenseStudio.Controls;

/// <summary>
/// The Graphs panel's Mueller tab: the measured Mueller matrix (<see cref="AnalysisSession.CurrentMueller"/>), normalized to
/// M11, as a 4×4 grid of small plots of each element against wavelength, one marker per LED in its colour, on −1…1 or each on
/// its own scale (Auto scale: the plotted values' own minimum to maximum); m11 is 1 (the normalization). The header's Model
/// picks what the measurement is compared with (<see cref="AnalysisSession.MuellerModel"/>): the layer model's matrix (the
/// 4×4 model's with Mueller matrix modeling; with standard modeling the isotropic matrix of its N, C, S), or a polarizer or
/// a waveplate fitted to the matrix (Fit results lists it; the waveplate's also offers its axis dispersion, a refit). The
/// model's elements are drawn as a dashed curve as the measurement would read them: the source polarizer's light has a small
/// circular part, the same at every position, so in a 12-element measurement the sample's response to it lands in the first
/// three columns (<see cref="MuellerData.FoldIn"/>), and the model's curves include that the same way. The measured values are
/// always shown as measured (user rule: no correction of measured data). With the source waveplate rotator (firmware 9.15) all
/// 16 elements are measured, and the fourth column is plotted as the others are (nothing folds in). Without it, the fourth
/// column (circular input) isn't measured, since a linear polarizer can't make it: it shows the model's own column. Measured
/// points aren't joined. Dragging across any plot zooms every plot to that wavelength range; a double-click (or Reset zoom)
/// shows them all again.
/// </summary>
public sealed partial class MuellerMatrixView : UserControl
{
    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
    private readonly Button _resetZoom = new() { Content = "Reset zoom", Visibility = Visibility.Collapsed };
    // Short choices (their tooltips say more), at the longest one's width so the header doesn't shift with the choice.
    private readonly ComboBox _model = new() { MinWidth = 112, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBoxItem _isotropicItem = new() { Content = "Layer model" };

    // The Analysis window's retarder or polarizer model (MuellerModelKind.Element): enabled while the model is one.
    private readonly ComboBoxItem _elementItem = new() { Content = "Analysis model" };
    private readonly Button _fitResults = new() { Content = "Fit results", Visibility = Visibility.Collapsed };
    // Wide enough for the waveplate's table (a flyout's default is about 456 px).
    private readonly Flyout _results = new()
    {
        Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter)) { Setters = { new Setter(FrameworkElement.MaxWidthProperty, 900.0) } },
    };
    private readonly ToggleButton _difference = new() { Content = "Difference" };
    private readonly ToggleButton _autoScale = new() { Content = "Auto scale" };
    private readonly Button _copy = new() { Content = "Copy" };
    private bool _syncingModel;

    // The display options outlive the view (it is rebuilt when the page is): one setting for the app's run.
    private static bool s_autoScale;

    /// <summary>The Film Sense font, as on the graphs.</summary>
    private static readonly FontFamily FsFont = new("ms-appx:///Assets/Fonts/FilmSense-LightStandard.ttf#FilmSense Light");

    // The wavelength window (nm) the plots are zoomed to; null = every LED.
    private double? _zoomLo, _zoomHi;

    // Each data plot's area from the last draw, and the wavelength range drawn across it.
    private readonly List<Rect> _plots = new();
    private double _x0, _x1;

    // A drag across a plot: the plot it started on, where (px and nm), and the bands it draws on every plot.
    private int _dragPlot = -1;
    private double _anchorPx, _anchorNm;
    private bool _armed, _dragging;
    private readonly List<Rectangle> _bands = new();

    public MuellerMatrixView()
    {
        // In MuellerModelKind's order (the selected index is the kind).
        var noneItem = new ComboBoxItem { Content = "None" };
        var polarizerItem = new ComboBoxItem { Content = "Polarizer" };
        var waveplateItem = new ComboBoxItem { Content = "Waveplate" };
        _model.Items.Add(noneItem);
        _model.Items.Add(_isotropicItem);
        _model.Items.Add(polarizerItem);
        _model.Items.Add(waveplateItem);
        _model.Items.Add(_elementItem);
        ToolTipService.SetToolTip(_elementItem, "The Analysis window's retarder or polarizer model (Model menu): at the LEDs averaged over each band, "
            + "and its smooth curve what an LED centred at each wavelength would read (fringes faster than a band wash out)");
        _autoScale.IsChecked = s_autoScale;
        ToolTipService.SetToolTip(_model, "What the measurement is compared with: None; Layer model, the Analysis window's layer model "
            + "(what Fit fits); Polarizer, a linear diattenuating retarder fitted to the matrix: one axis θ, and a "
            + "diattenuation and a retardance per LED; Waveplate, a linear retarder fitted to the matrix: one fast axis θ, and per LED "
            + "a retardance, an optical rotation and a dephasing");
        ToolTipService.SetToolTip(noneItem, "The measurement alone");
        ToolTipService.SetToolTip(_isotropicItem, "The Analysis window's layer model: its Mueller matrix with Mueller matrix modeling (the fit is to "
            + "the elements); with standard modeling, the isotropic matrix of its N, C, S (the fit is to N, C, S)");
        ToolTipService.SetToolTip(polarizerItem, "A polarizer fitted to the matrix: a linear diattenuating retarder, one axis θ for every LED, and a diattenuation and a retardance per LED");
        ToolTipService.SetToolTip(waveplateItem, "A waveplate fitted to the matrix: a linear retarder with its fast axis θ (one for every LED), plus per LED "
            + "an optical rotation and a dephasing (a spread of the retardance across the beam)");
        ToolTipService.SetToolTip(_resetZoom, "Show every wavelength again (or double-click a plot)");
        ToolTipService.SetToolTip(_difference, "Difference mode: each element measured − model (the model is the 0 line). Needs a model.");
        ToolTipService.SetToolTip(_autoScale, "Each element on its own scale, from the lowest to the highest value plotted (labelled at them); off: every element on one scale: −1 to 1, or in Difference mode ± the largest difference");
        ToolTipService.SetToolTip(_copy, "Copies the matrix as shown, as a table (tab-separated) for a spreadsheet: measured, or measured − model in Difference mode");

        // Two rows, so the header fits the narrowest graph column (about 460 px) with nothing cut off: the model and the
        // display options; under them the summary (the polarizer's result first) across the width Reset zoom and Copy leave.
        var modelBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        modelBox.Children.Add(new TextBlock { Text = "Model", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        modelBox.Children.Add(_model);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var item in new FrameworkElement[] { modelBox, _fitResults, _difference, _autoScale }) options.Children.Add(item);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_resetZoom);
        actions.Children.Add(_copy);
        var info = new Grid { ColumnSpacing = 8 };
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(actions, 1);
        info.Children.Add(_summary);
        info.Children.Add(actions);
        var header = new StackPanel { Spacing = 4, Margin = new Thickness(0, 2, 0, 6) };
        header.Children.Add(options);
        header.Children.Add(info);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_canvas, 1);
        root.Children.Add(header);
        root.Children.Add(_canvas);
        Content = root;

        _results.Opening += (_, _) => _results.Content = FitResultsContent();
        _fitResults.Flyout = _results;

        _canvas.SizeChanged += (_, _) => Redraw();
        ActualThemeChanged += (_, _) => Redraw();
        _model.SelectionChanged += (_, _) =>
        {
            if (_syncingModel || _model.SelectedIndex < 0) return;
            AppServices.Analysis.SetMuellerModel((MuellerModelKind)_model.SelectedIndex);   // MuellerModelChanged redraws
        };
        _autoScale.Click += (_, _) =>
        {
            s_autoScale = _autoScale.IsChecked == true;
            Redraw();
        };
        _difference.Click += (_, _) =>
        {
            Redraw();
            DifferenceModeChanged?.Invoke(this, EventArgs.Empty);   // the Graphs panel's Difference mode option follows
        };
        _copy.Click += (_, _) => Copy();
        _resetZoom.Click += (_, _) => ResetZoom();
        _canvas.PointerPressed += Canvas_PointerPressed;
        _canvas.PointerMoved += Canvas_PointerMoved;
        _canvas.PointerReleased += Canvas_PointerReleased;
        _canvas.PointerCaptureLost += (_, _) => EndDrag();
        _canvas.DoubleTapped += (_, e) => { e.Handled = true; ResetZoom(); };
        Loaded += (_, _) =>
        {
            AppServices.Analysis.MuellerChanged -= OnMuellerChanged;
            AppServices.Analysis.MuellerChanged += OnMuellerChanged;
            AppServices.Analysis.GeneratedChanged -= OnGeneratedChanged;
            AppServices.Analysis.GeneratedChanged += OnGeneratedChanged;
            AppServices.Analysis.MuellerModelChanged -= OnGeneratedChanged;
            AppServices.Analysis.MuellerModelChanged += OnGeneratedChanged;
            Redraw();
        };
        Unloaded += (_, _) =>
        {
            AppServices.Analysis.MuellerChanged -= OnMuellerChanged;
            AppServices.Analysis.GeneratedChanged -= OnGeneratedChanged;
            AppServices.Analysis.MuellerModelChanged -= OnGeneratedChanged;
        };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => { if (Visibility == Visibility.Visible) Redraw(); });
    }

    /// <summary>Difference mode: each measured element minus the model's at its LED, so the model is the 0 line. The Graphs
    /// panel keeps it in step with its Difference mode option (graph options menu), both ways.</summary>
    public bool DifferenceMode
    {
        get => _difference.IsChecked == true;
        set
        {
            if (DifferenceMode == value) return;
            _difference.IsChecked = value;
            Redraw();
        }
    }

    /// <summary>The user turned Difference mode on or off with this view's own button.</summary>
    public event EventHandler? DifferenceModeChanged;

    // A new measurement shows every wavelength; another sample of a set of Mueller matrix files keeps the zoom.
    private void OnMuellerChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (e is not MuellerSampleShownEventArgs) _zoomLo = _zoomHi = null;
        Redraw();
    });

    // A fit, a new layer model or another model chosen: the model curves (the zoom stays).
    private void OnGeneratedChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Redraw);

    /// <summary>What the grid shows of the measurement at the LEDs: as measured (never corrected), or in Difference mode
    /// measured − the model as the measurement would read it. NaN where the model has no value at an LED it needs.</summary>
    private sealed class Shown
    {
        private readonly MuellerData _data;
        private readonly IMuellerModel? _atLeds;
        private readonly Dictionary<double, int> _index = new();

        public Shown(MuellerData data, IMuellerModel? atLeds, bool difference)
        {
            _data = data;
            _atLeds = atLeds;
            Difference = difference && atLeds is not null;
            if (atLeds is not null)
                for (int k = 0; k < atLeds.Wavelengths.Length; k++) _index.TryAdd(atLeds.Wavelengths[k], k);
        }

        public bool Difference { get; }

        /// <summary>LED <paramref name="m"/>'s element (i, j) as shown; NaN in the fourth column at an LED that wasn't solved for
        /// all 16 elements.</summary>
        public double Value(int m, int i, int j)
        {
            if (!_data.IsMeasured(m, j)) return double.NaN;
            double v = _data.Element(m, i, j);
            if (!Difference) return v;
            if (!_index.TryGetValue(_data.Wavelengths[m], out int k)) return double.NaN;
            return v - MuellerData.FoldedElement(_atLeds!, k, i, j, _data.FoldInOf(m));
        }

        /// <summary>A model curve's element (i, j) at its point <paramref name="q"/>: columns 1–3 as the measurement would read
        /// them (its response to the source's small circular part included; between LEDs from theirs); column 4 the model's own.</summary>
        public double Curve(IMuellerModel curve, int q, int i, int j) =>
            j >= MuellerData.Columns ? curve.Element(q, i, j)
            : MuellerData.FoldedElement(curve, q, i, j, _data.FoldInAt(curve.Wavelengths[q]));

        /// <summary>What a value shown is, for tooltips and the copied table's header.</summary>
        public string What(string name) => Difference ? $"{name} − model" : name;
    }

    private void ResetZoom()
    {
        if (_zoomLo is null) return;
        _zoomLo = _zoomHi = null;
        Redraw();
    }

    private Brush Ink(byte alpha) => new SolidColorBrush(ActualTheme == ElementTheme.Light
        ? Color.FromArgb(alpha, 0, 0, 0) : Color.FromArgb(alpha, 255, 255, 255));

    /// <summary>An angle and its standard error with the decimals that show the error to two digits.</summary>
    private static string Angle(double value, double error)
    {
        var c = CultureInfo.CurrentCulture;
        int decimals = error > 0 && double.IsFinite(error) ? Math.Clamp(1 - (int)Math.Floor(Math.Log10(error)), 1, 4) : 2;
        return $"{value.ToString("F" + decimals, c)}° ± {error.ToString("F" + decimals, c)}°";
    }

    /// <summary>The polarizer fit in a few words: its axis (or that it is undetermined) and its misfit.</summary>
    private static string PolarizerSummary(PolarizerFit? fit)
    {
        if (fit is null) return "Polarizer: no LED to fit";
        string axis = fit.ThetaDetermined ? $"Polarizer θ = {Angle(fit.ThetaDeg, fit.ThetaErrorDeg)}" : "Polarizer θ undetermined (no LED fixes the axis)";
        return $"{axis}, rms misfit {fit.OverallRms.ToString("0.00000", CultureInfo.CurrentCulture)}";
    }

    /// <summary>The waveplate fit in a few words: its fast axis (or that it is undetermined), its retardance at the middle LED,
    /// and its misfit.</summary>
    private static string WaveplateSummary(WaveplateFit? fit)
    {
        if (fit is null) return "Waveplate: no LED to fit";
        var c = CultureInfo.CurrentCulture;
        var m = fit.Model;
        int r = fit.ReferenceIndex;
        string axis = !fit.ThetaDetermined ? "Waveplate θ undetermined (no LED fixes the axis)"
            : $"Waveplate θ = {Angle(fit.ThetaDeg, fit.ThetaErrorDeg)}{(fit.OwnAxis.Any(b => b) ? " (the LEDs' mean; axis per LED)" : "")}";
        string retardance = $"δ = {m.DeltaDeg[r].ToString("0.0", c)}° at {m.Wavelengths[r].ToString("0", c)} nm ({m.RetardationNm(r).ToString("0.0", c)} nm)";
        return $"{axis}, {retardance}, rms misfit {fit.OverallRms.ToString("0.00000", c)}";
    }

    private static string Summary(MuellerData d, AnalysisSession session, bool model, bool difference)
    {
        var c = CultureInfo.CurrentCulture;
        var kind = session.MuellerModel;
        var parts = new List<string>();
        // The fit first: seen where the line is trimmed.
        if (kind == MuellerModelKind.Polarizer) parts.Add(PolarizerSummary(session.MuellerPolarizerFit));
        else if (kind == MuellerModelKind.Waveplate) parts.Add(WaveplateSummary(session.MuellerWaveplateFit));
        parts.Add(MuellerData.GeometryText(d.Geometry));
        // The element count only where it says something: a run of the polarizer alone is always 12 elements, as before.
        if (d.HasColumn4 || d.PlateRun) parts.Add(ElementsText(d));
        // 16-element LEDs whose usable positions left a poorly conditioned set (less certain elements; MuellerData.PoorCondition).
        if (d.PoorlyConditioned() is { Count: > 0 } poor)
            parts.Add("poorly conditioned at " + string.Join(", ", poor.Select(p =>
                $"{(p.Led < d.Wavelengths.Length ? d.Wavelengths[p.Led] : 0).ToString("0", c)} nm (condition number {p.Condition.ToString("0", c)})")));
        // A source waveplate run's LEDs left unsolved (MuellerData.Solve).
        if (d.TooFewPositions() is { Count: > 0 } few)
            parts.Add("not solved at " + string.Join(", ", few.Select(m => d.Wavelengths[m].ToString("0", c) + " nm")) + " (too few usable positions)");
        parts.Add("normalized to M11");
        parts.Add(d.PlateRun ? "source waveplate" : d.MmCalibrated ? "MM calibration" : "no MM calibration");
        if (d.Time != default) parts.Add(d.Time.ToString("g", c));
        if (double.IsFinite(d.SecondsPerPosition)) parts.Add($"{d.SecondsPerPosition.ToString("0.###", c)} s per position");
        var res = d.Residual.Where(v => double.IsFinite(v)).ToArray();
        if (res.Length > 0) parts.Add($"residual ≤ {res.Max().ToString("0.0000", c)}");
        // Overload is per position (every LED leaves it out); LEDs the instrument skips (its no-UV setting) aren't it.
        int over = d.Raw?.Positions.Count(p => p.Overload) ?? 0;
        if (over > 0) parts.Add($"{over} of {d.Raw!.Positions.Count} {(d.PlateRun ? "positions" : "polarizer positions")} left out (overloaded, too little light or too noisy)");
        if (kind == MuellerModelKind.Element && session.Element is { } el)
            parts.Insert(0, $"{el.Name} model" + (double.IsFinite(session.ElementRmse) ? $": RMSE ×1000 {(session.ElementRmse * 1000).ToString("0.000", c)}" : ""));
        string name = kind switch
        {
            MuellerModelKind.Polarizer => "polarizer model",
            MuellerModelKind.Waveplate => "waveplate model",
            MuellerModelKind.Element => (session.Element?.Name.ToLowerInvariant() ?? "element") + " model",
            _ => session.FitsMuellerElements ? "layer model" : "layer model (isotropic, from its N, C, S)",
        };
        if (kind == MuellerModelKind.Isotropic && !model) parts.Add("layer model: none generated yet");
        if (difference) parts.Add("difference: measured − model (the model is the dashed 0 line)");
        else if (model) parts.Add($"dashed: the {name} as the instrument would read it");
        return string.Join("  ·  ", parts);
    }

    /// <summary>"16 elements" (every solved LED of a source waveplate run), "12 elements" (none), or both counts when some LEDs
    /// had only 12. Shown for source waveplate runs only.</summary>
    private static string ElementsText(MuellerData d)
    {
        var solved = Enumerable.Range(0, d.Wavelengths.Length).Where(m => m < d.Matrix.Length && double.IsFinite(d.Element(m, 0, 0))).ToArray();
        int full = solved.Count(m => d.IsMeasured(m, 3));
        return full == 0 ? "12 elements"
            : full == solved.Length ? "16 elements"
            : $"16 elements at {full} of {solved.Length} LEDs (12 at the others)";
    }

    /// <summary>Keeps the header's Model selector and Fit results in step with the session.</summary>
    private void SyncHeader(MuellerData? d, IMuellerModel? atLeds)
    {
        var session = AppServices.Analysis;
        _syncingModel = true;
        _isotropicItem.IsEnabled = session.MeasuredIsMuellerNcs;
        _elementItem.IsEnabled = session.IsElementMode;
        int index = (int)session.MuellerModel;
        if (_model.SelectedIndex != index) _model.SelectedIndex = index;
        _syncingModel = false;
        _model.IsEnabled = d is not null;
        bool fitted = session.MuellerModel switch
        {
            MuellerModelKind.Polarizer => session.MuellerPolarizerFit is not null,
            MuellerModelKind.Waveplate => session.MuellerWaveplateFit is not null,
            _ => false,
        };
        _fitResults.Visibility = d is not null && fitted ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(_fitResults, session.MuellerModel == MuellerModelKind.Waveplate
            ? "The waveplate fit: its fast axis, and per LED the retardance, the optical rotation, the dephasing and the misfit; and its axis dispersion (a refit)"
            : "The polarizer fit: its axis, and per LED the diattenuation, the retardance and the misfit");
        _difference.IsEnabled = atLeds is not null;
    }

    private void Redraw()
    {
        _canvas.Children.Clear();
        _plots.Clear();
        _bands.Clear();
        _armed = _dragging = false;   // a drag under way ends with the plots it was on
        _dragPlot = -1;
        var session = AppServices.Analysis;
        var d = session.CurrentMueller;
        var atLeds = d is null ? null : session.MuellerModelAtLeds;
        // The curve: the isotropic model's smooth one where Smooth Plot made one; the polarizer and the waveplate exist only at
        // the LEDs (the curve joins their values there).
        var model = d is null ? null : session.MuellerModelCurve(smooth: true);
        SyncHeader(d, atLeds);
        var shown = d is null ? null : new Shown(d, atLeds, DifferenceMode);
        bool difference = shown?.Difference == true;   // Difference mode needs a model
        string summary = d is null ? string.Empty : Summary(d, session, model is not null, difference);
        _summary.Text = summary;
        ToolTipService.SetToolTip(_summary, summary.Length > 0 ? summary : null);   // all of it, where the line is trimmed
        _copy.IsEnabled = d is not null;
        _resetZoom.Visibility = _zoomLo is null ? Visibility.Collapsed : Visibility.Visible;
        double w = _canvas.ActualWidth, h = _canvas.ActualHeight;
        if (d is null || shown is null || d.Wavelengths.Length == 0 || w < 240 || h < 200 || Visibility != Visibility.Visible) return;

        var grid = Ink(0x30);
        var muted = Ink(0x9E);
        var ink = Ink(0xE4);

        const double gap = 8, axis = 36;
        double tileW = (w - 3 * gap) / 4, tileH = (h - axis - 3 * gap) / 4;
        if (_zoomLo is { } zl && _zoomHi is { } zh)
        {
            _x0 = zl;
            _x1 = zh;
        }
        else
        {
            // Every LED with a solved matrix (one the instrument skips, its no-UV setting, has none and isn't shown).
            var solved = Enumerable.Range(0, d.Wavelengths.Length).Where(m => double.IsFinite(d.Element(m, 0, 0)))
                .Select(m => d.Wavelengths[m]).ToArray();
            if (solved.Length == 0) solved = d.Wavelengths;
            double xMin = solved.Min(), xMax = solved.Max();
            double pad = xMax > xMin ? 0.06 * (xMax - xMin) : 20;
            _x0 = xMin - pad;
            _x1 = xMax + pad;
        }
        double x0 = _x0, x1 = _x1;
        bool InView(double nm) => nm >= x0 && nm <= x1;
        double span = x1 - x0;
        bool auto = _autoScale.IsChecked == true;

        // The columns measured: all four where some LED was solved for 16 elements (a source waveplate run).
        int measuredCols = d.HasColumn4 ? MuellerData.AllColumns : MuellerData.Columns;

        // Difference mode without Auto scale: every plot on one scale, ± the largest |measured − model| in view.
        double commonHalf = 0;
        if (difference && !auto)
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < measuredCols; j++)
                    for (int m = 0; m < d.Wavelengths.Length; m++)
                    {
                        double v = shown.Value(m, i, j);
                        if (double.IsFinite(v) && InView(d.Wavelengths[m])) commonHalf = Math.Max(commonHalf, Math.Abs(v));
                    }
        var common = MuellerYScale.Symmetric(Math.Max(commonHalf * 1.15, 1e-4));

        // First every plot's values and scale, so that one label margin (the widest y-axis value plus a gap) can keep every
        // label clear of its axis and every plot lined up with the others in its column.
        var tiles = new (string Name, bool Measured, double[] Values, int[] InView, (double Nm, double V)[] Curve, MuellerYScale Scale)?[4, 4];
        double labelWidth = 0;
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                // The fourth column is measured with the source waveplate; without it (a linear polarizer makes no circular
                // input) it isn't: with a model it shows the model's element; without one, or in Difference mode (nothing
                // measured to subtract from), it says so.
                bool measured = j < measuredCols;
                if (!measured && (model is null || difference)) continue;

                var values = measured   // m11 is 1, the normalization
                    ? Enumerable.Range(0, d.Wavelengths.Length).Select(m => shown.Value(m, i, j)).ToArray()
                    : Array.Empty<double>();
                var inView = Enumerable.Range(0, values.Length)
                    .Where(m => double.IsFinite(values[m]) && InView(d.Wavelengths[m])).ToArray();
                // The model's curve within the zoomed range (Difference mode: the 0 line instead).
                var curve = model is null || difference ? Array.Empty<(double Nm, double V)>()
                    : Enumerable.Range(0, model.Wavelengths.Length)
                        .Select(k => (Nm: model.Wavelengths[k], V: shown.Curve(model, k, i, j)))
                        .Where(q => double.IsFinite(q.V) && InView(q.Nm)).ToArray();

                // Auto scale: from the lowest to the highest value plotted (the points in view and the model's curve; in
                // Difference mode the model's 0 line too). Otherwise −1 to 1, or in Difference mode the common scale.
                var plotted = inView.Select(m => values[m]).Concat(curve.Select(q => q.V));
                if (difference) plotted = plotted.Append(0);
                var all = plotted.ToArray();
                var scale = auto && all.Length > 0 ? MuellerYScale.Fit(all.Min(), all.Max())
                    : difference ? common : MuellerYScale.Unit;
                tiles[i, j] = (MuellerData.ElementName(i, j), measured, values, inView, curve, scale);
                labelWidth = Math.Max(labelWidth, Math.Max(TextWidth(scale.Text(scale.LabelHi), 10), TextWidth(scale.Text(scale.LabelLo), 10)));
            }
        }
        double margin = Math.Max(30, Math.Ceiling(labelWidth) + 12);   // label (from left + 2) … 6 px … the axis line
        // Wavelength ticks at least 30 px apart on a plot (the labels are about 21 px wide).
        double plotWidth = tileW - margin - 10;
        double tick = new[] { 10.0, 20, 25, 50, 100, 200, 250, 500 }.FirstOrDefault(s => s / span * plotWidth >= 30, 1000);

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                double left = j * (tileW + gap), top = i * (tileH + gap);
                var frame = new Rectangle { Width = tileW, Height = tileH, Stroke = grid, StrokeThickness = 1, RadiusX = 4, RadiusY = 4 };
                Canvas.SetLeft(frame, left);
                Canvas.SetTop(frame, top);
                _canvas.Children.Add(frame);

                if (tiles[i, j] is not { } tile)
                {
                    PlaceTitle(MuellerData.ElementName(i, j), muted, left + margin, top + 3, tileW - margin - 10);
                    Place(Label("not measured", muted), left, top + tileH / 2 - 8, tileW, TextAlignment.Center);
                    continue;
                }
                var (name, measured, values, inView, curve, scale) = tile;
                double lo = scale.Lo, hi = scale.Hi;

                double px0 = left + margin, px1 = left + tileW - 10, py0 = top + 22, py1 = top + tileH - 8;
                if (px1 - px0 < 20 || py1 - py0 < 20) continue;
                _plots.Add(new Rect(px0, py0, px1 - px0, py1 - py0));
                double X(double v) => px0 + (v - x0) / (x1 - x0) * (px1 - px0);
                double Y(double v) => py1 - (Math.Clamp(v, lo, hi) - lo) / (hi - lo) * (py1 - py0);

                // The element's name centered over its plot, clear of the axis values.
                var title = PlaceTitle(name, measured ? ink : muted, px0, top + 3, px1 - px0);
                if (!measured)
                {
                    // The fourth column is the model's alone: "model" in the tile's top-right corner where it fits beside the
                    // centered name, and on the name's tooltip.
                    string why = $"{name} isn't measured (a linear polarizer makes no circular input): the model's own. "
                        + "The source's light has a small circular part, the same at every polarizer position, so the sample's response "
                        + "to it lands in columns 1–3 (air reads m41 ≈ that part); the model's curves there include it the same way";
                    ToolTipService.SetToolTip(title, why);
                    double nameRight = (px0 + px1) / 2 + TextWidth(name, 12) / 2, noteWidth = TextWidth("model", 10);
                    double noteLeft = left + tileW - 8 - noteWidth;
                    if (noteLeft >= nameRight + 6)
                    {
                        var note = Label("model", muted, 10);
                        ToolTipService.SetToolTip(note, why);   // it sits over the title's box, so it needs its own
                        Place(note, noteLeft, top + 5, noteWidth, TextAlignment.Right);
                    }
                }

                // The axis values right-aligned in the margin, ending 6 px short of the axis: at its ends, or with Auto scale at
                // the lowest and highest value plotted, with a tick there.
                double labelBox = margin - 8, yHi = Y(scale.LabelHi), yLo = Y(scale.LabelLo);
                Place(Label(scale.Text(scale.LabelHi), muted, 10), left + 2, yHi - 7, labelBox, TextAlignment.Right);
                if (scale.LabelLo != scale.LabelHi) Place(Label(scale.Text(scale.LabelLo), muted, 10), left + 2, yLo - 7, labelBox, TextAlignment.Right);
                _canvas.Children.Add(new Line { X1 = px0, X2 = px0, Y1 = py0, Y2 = py1, Stroke = grid, StrokeThickness = 1 });
                if (scale.MarksValues)
                    foreach (double y in scale.LabelLo != scale.LabelHi ? new[] { yHi, yLo } : new[] { yHi })
                        _canvas.Children.Add(new Line { X1 = px0 - 4, X2 = px0, Y1 = y, Y2 = y, Stroke = muted, StrokeThickness = 1 });
                if (lo < 0 && hi > 0)
                {
                    // Difference mode: the 0 line is the model, drawn as the model curve is.
                    double y0 = Y(0);
                    _canvas.Children.Add(new Line
                    {
                        X1 = px0, X2 = px1, Y1 = y0, Y2 = y0, Stroke = difference ? ink : grid, StrokeThickness = difference ? 1.5 : 1,
                        StrokeDashArray = difference ? new DoubleCollection { 4, 2 } : new DoubleCollection { 3, 3 },
                        IsHitTestVisible = false,
                    });
                    // Its value only where it doesn't run into the other values.
                    if (Math.Abs(y0 - yHi) >= 13 && Math.Abs(y0 - yLo) >= 13) Place(Label("0", muted, 10), left + 2, y0 - 7, labelBox, TextAlignment.Right);
                }

                // The model as a dashed curve, as on the Spectral tab; measured points aren't joined (the model joins them).
                if (curve.Length > 1)
                {
                    var points = new PointCollection();
                    foreach (var q in curve) points.Add(new Point(X(q.Nm), Y(q.V)));
                    _canvas.Children.Add(new Polyline
                    {
                        Points = points, Stroke = ink, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round,
                        StrokeDashArray = new DoubleCollection { 4, 2 }, IsHitTestVisible = false,
                    });
                }
                foreach (int m in inView)
                {
                    var dot = new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(LedSpectrumChart.WavelengthColor(d.Wavelengths[m])) };
                    Canvas.SetLeft(dot, X(d.Wavelengths[m]) - 4);
                    Canvas.SetTop(dot, Y(values[m]) - 4);
                    ToolTipService.SetToolTip(dot, $"{shown.What(name)} at {d.Wavelengths[m]:0} nm: {values[m].ToString("0.000000", CultureInfo.CurrentCulture)}");
                    _canvas.Children.Add(dot);
                }

                if (i == 3)
                {
                    for (double t = Math.Ceiling(x0 / tick) * tick; t <= x1; t += tick)
                        Place(Label(t.ToString("0", CultureInfo.CurrentCulture), muted, 10), X(t) - 20, top + tileH + 2, 40, TextAlignment.Center);
                }
            }
        }
        // Centered under the plots that are drawn: all four columns when the fourth is measured or shows the model.
        bool fourth = measuredCols == MuellerData.AllColumns || (model is not null && !difference);
        Place(Label("Wavelength (nm)", ink, 12), 0, h - 18, fourth ? w : 3 * tileW + 2 * gap, TextAlignment.Center);
    }

    // ---- The fit's results (the Fit results flyout): the polarizer's or the waveplate's ----

    private UIElement FitResultsContent() =>
        AppServices.Analysis.MuellerModel == MuellerModelKind.Waveplate ? WaveplateResultsContent() : PolarizerResultsContent();

    private UIElement PolarizerResultsContent()
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        if (AppServices.Analysis.MuellerPolarizerFit is not { } fit)
        {
            panel.Children.Add(new TextBlock { Text = "No polarizer fit." });
            return panel;
        }
        var c = CultureInfo.CurrentCulture;
        panel.Children.Add(new TextBlock { Text = "Polarizer: a linear diattenuating retarder", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = fit.ThetaDetermined
                ? $"Axis θ = {Angle(fit.ThetaDeg, fit.ThetaErrorDeg)} (every LED)"
                : $"Axis θ undetermined: no LED both stands out of the identity and fixes the axis to 9.5° (or better); a large misfit "
                  + $"can be why (the model doesn't suit the sample). The curves use {fit.ThetaDeg.ToString("0", c)}°.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 460,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"rms misfit {fit.OverallRms.ToString("0.00000", c)} ({fit.Points} elements, {fit.Parameters} parameters); ± one standard error",
            FontSize = 12, Opacity = 0.75,
        });

        var table = new Grid { ColumnSpacing = 14, RowSpacing = 2 };
        string[] heads = { "λ (nm)", "D", "±", "δ (°)", "±", "rms misfit" };
        for (int col = 0; col < heads.Length; col++) table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void Cell(string text, int row, int col, bool head = false, int colSpan = 1)
        {
            var t = new TextBlock { Text = text, FontSize = 12, HorizontalAlignment = head || colSpan > 1 ? HorizontalAlignment.Center : HorizontalAlignment.Right };
            if (head) t.Opacity = 0.75;
            Grid.SetRow(t, row);
            Grid.SetColumn(t, col);
            Grid.SetColumnSpan(t, colSpan);
            table.Children.Add(t);
        }
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int col = 0; col < heads.Length; col++) Cell(heads[col], 0, col, head: true);
        var model = fit.Model;
        for (int k = 0; k < model.Wavelengths.Length; k++)
        {
            int row = k + 1;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Cell(model.Wavelengths[k].ToString("0.0", c), row, 0);
            Cell(model.D[k].ToString("0.000000", c) + (fit.DAtBound[k] ? "*" : ""), row, 1);
            Cell(fit.DError[k].ToString("0.000000", c), row, 2);
            if (fit.DeltaDetermined[k])
            {
                Cell(model.DeltaDeg[k].ToString("0.000", c), row, 3);
                Cell(fit.DeltaErrorDeg[k].ToString("0.000", c), row, 4);
            }
            else Cell("undetermined", row, 3, colSpan: 2);
            Cell(fit.Rms[k].ToString("0.000000", c), row, 5);
        }
        panel.Children.Add(table);
        void Note(string text) => panel.Children.Add(new TextBlock { Text = text, FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 });
        if (fit.DAtBound.Any(b => b))
            Note("* |D| = 1 to within the noise: an ideal polarizer there, so no light is left to retard (δ undetermined), and D's ± "
                + "is from m12, m13, m21 and m31 alone. The model has no depolarization: a polarizer that lets a little unpolarized "
                + "light through reads |D| = 1 too, and the rms misfit shows the leak.");
        if (Enumerable.Range(0, model.Wavelengths.Length).Any(k => !fit.DeltaDetermined[k] && !fit.DAtBound[k]))
            Note("δ undetermined where |D| < 1: its standard error there is over 19°.");
        var copy = new Button { Content = "Copy", HorizontalAlignment = HorizontalAlignment.Right };
        ToolTipService.SetToolTip(copy, "Copies the fit as a table (tab-separated), for a spreadsheet");
        copy.Click += (_, _) => SetClipboard(FitResultsText(fit));
        panel.Children.Add(copy);
        return panel;
    }

    private static string FitResultsText(PolarizerFit fit)
    {
        var c = CultureInfo.CurrentCulture;
        var sb = new StringBuilder("Polarizer fit (linear diattenuating retarder)\r\n");
        sb.Append("Axis (deg)\t").Append(fit.ThetaDetermined
            ? $"{fit.ThetaDeg.ToString("0.0000", c)}\t{fit.ThetaErrorDeg.ToString("0.0000", c)}"
            : "undetermined").Append("\r\n");
        sb.Append("RMS misfit\t").Append(fit.OverallRms.ToString("0.000000", c)).Append("\r\n");
        sb.Append("Wavelength (nm)\tD\tD error\tRetardance (deg)\tRetardance error (deg)\tRMS misfit\tNote\r\n");
        var model = fit.Model;
        for (int k = 0; k < model.Wavelengths.Length; k++)
        {
            sb.Append(model.Wavelengths[k].ToString("0.00", c)).Append('\t').Append(model.D[k].ToString("0.000000", c))
              .Append('\t').Append(fit.DError[k].ToString("0.000000", c)).Append('\t')
              .Append(fit.DeltaDetermined[k] ? $"{model.DeltaDeg[k].ToString("0.0000", c)}\t{fit.DeltaErrorDeg[k].ToString("0.0000", c)}" : "undetermined\t")
              .Append('\t').Append(fit.Rms[k].ToString("0.000000", c))
              .Append('\t').Append(fit.DAtBound[k] ? "|D| = 1 within the noise (D error from m12, m13, m21, m31; no depolarization in the model)" : "")
              .Append("\r\n");
        }
        return sb.ToString();
    }

    private UIElement WaveplateResultsContent()
    {
        var session = AppServices.Analysis;
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        if (session.MuellerWaveplateFit is not { } fit)
        {
            panel.Children.Add(new TextBlock { Text = "No waveplate fit." });
            return panel;
        }
        var c = CultureInfo.CurrentCulture;
        var model = fit.Model;
        bool own = fit.OwnAxis.Any(b => b);
        panel.Children.Add(new TextBlock { Text = "Waveplate: a linear retarder with optical rotation and dephasing", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = !fit.ThetaDetermined
                ? $"Fast axis θ undetermined: no LED's linear retardance both stands out of its noise and fixes the axis to 9.5° (or "
                  + $"better); a large misfit can be why (the model doesn't suit the sample). The curves use {fit.ThetaDeg.ToString("0", c)}°."
                : own ? $"Fast axis θ = {Angle(fit.ThetaDeg, fit.ThetaErrorDeg)}, the LEDs' mean (each LED's own is θ + Δθ)"
                : $"Fast axis θ = {Angle(fit.ThetaDeg, fit.ThetaErrorDeg)} (every LED)",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 620,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"rms misfit {fit.OverallRms.ToString("0.00000", c)} ({fit.Points} elements, {fit.Parameters} parameters); ± one standard error",
            FontSize = 12, Opacity = 0.75,
        });
        var dispersion = new CheckBox { Content = "Axis per LED (axis dispersion)", IsChecked = session.MuellerWaveplateAxisDispersion };
        ToolTipService.SetToolTip(dispersion, "Gives each LED its own axis θ + Δθ (the Δθ summing to 0, θ their mean) and fits again. Off by default: "
            + "the instrument's own frame turns a little from LED to LED (up to about 1.2° on fs50 with its source waveplate), and with this "
            + "on that turn is fitted as the sample's axis dispersion.");
        dispersion.Click += (_, _) =>
        {
            session.SetMuellerWaveplateAxisDispersion(dispersion.IsChecked == true);   // refits; MuellerModelChanged redraws the plots
            DispatcherQueue.TryEnqueue(() => _results.Content = FitResultsContent());   // the open flyout shows the new fit
        };
        panel.Children.Add(dispersion);

        var table = new Grid { ColumnSpacing = 14, RowSpacing = 2 };
        var heads = new List<string> { "λ (nm)", "δ (°)", "±", "Retardation (nm)", "γ (°)", "±", "Depolarization (σ)" };
        if (own) heads.AddRange(new[] { "Δθ (°)", "±" });
        heads.Add("rms misfit");
        for (int col = 0; col < heads.Count; col++) table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void Cell(string text, int row, int col, bool head = false)
        {
            var t = new TextBlock { Text = text, FontSize = 12, HorizontalAlignment = head ? HorizontalAlignment.Center : HorizontalAlignment.Right };
            if (head) t.Opacity = 0.75;
            Grid.SetRow(t, row);
            Grid.SetColumn(t, col);
            table.Children.Add(t);
        }
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int col = 0; col < heads.Count; col++) Cell(heads[col], 0, col, head: true);
        for (int k = 0; k < model.Wavelengths.Length; k++)
        {
            int row = k + 1, col = 0;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Cell(model.Wavelengths[k].ToString("0.0", c), row, col++);
            Cell(model.DeltaDeg[k].ToString("0.000", c), row, col++);
            Cell(fit.DeltaErrorDeg[k].ToString("0.000", c), row, col++);
            Cell(model.RetardationNm(k).ToString("0.00", c), row, col++);
            Cell(model.GammaDeg[k].ToString("0.000", c), row, col++);
            Cell(Number(fit.GammaErrorDeg[k], "0.000"), row, col++);
            Cell(fit.Dephased[k]
                ? $"{model.Depolarization(k).ToString("0.0000", c)} ± {fit.DepolarizationError[k].ToString("0.0000", c)} ({model.SigmaDeg[k].ToString("0.0", c)}°)"
                : "—", row, col++);
            if (own)
            {
                Cell(fit.OwnAxis[k] ? model.AxisOffsetDeg[k].ToString("+0.000;-0.000;0.000", c) : "—", row, col++);
                Cell(fit.OwnAxis[k] ? fit.AxisOffsetErrorDeg[k].ToString("0.000", c) : "", row, col++);
            }
            Cell(fit.Rms[k].ToString("0.000000", c), row, col);
        }
        panel.Children.Add(table);
        void Note(string text) => panel.Children.Add(new TextBlock { Text = text, FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, MaxWidth = 620 });
        Note("δ, the linear retardance, runs on from LED to LED (past 180° at a short wavelength, not wrapped); the retardation is δ/360°·λ. "
            + "γ, the circular retardance, is an optical rotation of γ/2: a positive γ turns the polarization's azimuth by −γ/2.");
        Note("Depolarization 1 − exp(−σ²/2): the share of the polarization perpendicular to the axis that is lost to a spread σ of the "
            + "retardance across the beam (σ in brackets).");
        if (fit.Dephased.Any(b => !b))
            Note($"— σ isn't fitted where the LED's retardance is within {WaveplateFit.RetardanceNoiseMultiple.ToString("0", c)} times its noise of 0: there is nothing to dephase.");
        if (own)
            Note("Δθ: each LED's own axis is θ + Δθ. The instrument's own frame turning a little from LED to LED reads as Δθ too.");
        var copy = new Button { Content = "Copy", HorizontalAlignment = HorizontalAlignment.Right };
        ToolTipService.SetToolTip(copy, "Copies the fit as a table (tab-separated), for a spreadsheet");
        copy.Click += (_, _) => SetClipboard(WaveplateResultsText(fit));
        panel.Children.Add(copy);
        return panel;
    }

    /// <summary>A number in the current culture; empty where there is none (NaN, infinite).</summary>
    private static string Number(double value, string format) =>
        double.IsFinite(value) ? value.ToString(format, CultureInfo.CurrentCulture) : "";

    private static string WaveplateResultsText(WaveplateFit fit)
    {
        var model = fit.Model;
        var sb = new StringBuilder("Waveplate fit (linear retarder with optical rotation and dephasing)\r\n");
        sb.Append("Fast axis (deg)\t").Append(fit.ThetaDetermined ? $"{Number(fit.ThetaDeg, "0.0000")}\t{Number(fit.ThetaErrorDeg, "0.0000")}" : "undetermined")
          .Append(fit.OwnAxis.Any(b => b) ? "\tthe LEDs' mean" : "").Append("\r\n");
        sb.Append("Axis per LED\t").Append(fit.AxisDispersion ? "on" : "off").Append("\r\n");
        sb.Append("RMS misfit\t").Append(Number(fit.OverallRms, "0.000000")).Append("\r\n");
        sb.Append("Wavelength (nm)\tRetardance (deg)\tRetardance error (deg)\tRetardation (nm)\tRetardation error (nm)\tCircular retardance (deg)\t"
            + "Circular retardance error (deg)\tRotary power (deg)\tDepolarization\tDepolarization error\tSigma (deg)\tSigma error (deg)\t"
            + "Axis offset (deg)\tAxis offset error (deg)\tRMS misfit\r\n");
        for (int k = 0; k < model.Wavelengths.Length; k++)
        {
            bool dephased = fit.Dephased[k], own = fit.OwnAxis[k];
            sb.Append(Number(model.Wavelengths[k], "0.00"))
              .Append('\t').Append(Number(model.DeltaDeg[k], "0.0000")).Append('\t').Append(Number(fit.DeltaErrorDeg[k], "0.0000"))
              .Append('\t').Append(Number(model.RetardationNm(k), "0.0000")).Append('\t').Append(Number(fit.RetardationErrorNm[k], "0.0000"))
              .Append('\t').Append(Number(model.GammaDeg[k], "0.0000")).Append('\t').Append(Number(fit.GammaErrorDeg[k], "0.0000"))
              .Append('\t').Append(Number(-model.OpticalRotationDeg(k), "0.0000"))   // the retarder model's ρ: the azimuth turns by +ρ
              .Append('\t').Append(dephased ? Number(model.Depolarization(k), "0.000000") : "not fitted").Append('\t').Append(Number(fit.DepolarizationError[k], "0.000000"))
              .Append('\t').Append(dephased ? Number(model.SigmaDeg[k], "0.000") : "").Append('\t').Append(Number(fit.SigmaErrorDeg[k], "0.000"))
              .Append('\t').Append(own ? Number(model.AxisOffsetDeg[k], "0.0000") : "").Append('\t').Append(own ? Number(fit.AxisOffsetErrorDeg[k], "0.0000") : "")
              .Append('\t').Append(Number(fit.Rms[k], "0.000000"))
              .Append("\r\n");
        }
        return sb.ToString();
    }

    // ---- Drag to zoom: the band shows on every plot (they share the wavelength axis) ----

    private double ToNm(int plot, double px)
    {
        var r = _plots[plot];
        return _x0 + (Math.Clamp(px, r.Left, r.Right) - r.Left) / r.Width * (_x1 - _x0);
    }

    private void Canvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas);
        if (!p.Properties.IsLeftButtonPressed) return;
        int hit = _plots.FindIndex(r => r.Contains(p.Position));
        if (hit < 0) return;
        _dragPlot = hit;
        _anchorPx = p.Position.X;
        _anchorNm = ToNm(hit, p.Position.X);
        _armed = true;
        _canvas.CapturePointer(e.Pointer);
    }

    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPlot < 0 || (!_armed && !_dragging)) return;
        double px = e.GetCurrentPoint(_canvas).Position.X;
        if (_armed)
        {
            if (Math.Abs(px - _anchorPx) < 4) return;   // still a click, not a drag
            _armed = false;
            _dragging = true;
            foreach (var r in _plots)
            {
                var band = new Rectangle
                {
                    Height = r.Height, Stroke = new SolidColorBrush(Colors.Gray), StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 4, 4 }, Fill = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80)),
                    IsHitTestVisible = false,
                };
                Canvas.SetTop(band, r.Top);
                Canvas.SetZIndex(band, 10_000);
                _bands.Add(band);
                _canvas.Children.Add(band);
            }
        }
        double nm = ToNm(_dragPlot, px), lo = Math.Min(nm, _anchorNm), hi = Math.Max(nm, _anchorNm);
        for (int k = 0; k < _bands.Count && k < _plots.Count; k++)
        {
            var r = _plots[k];
            double a = r.Left + (lo - _x0) / (_x1 - _x0) * r.Width, b = r.Left + (hi - _x0) / (_x1 - _x0) * r.Width;
            Canvas.SetLeft(_bands[k], a);
            _bands[k].Width = Math.Max(0, b - a);
        }
    }

    private void Canvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPlot < 0) return;
        bool zoom = _dragging;
        double nm = zoom ? ToNm(_dragPlot, e.GetCurrentPoint(_canvas).Position.X) : 0;
        _canvas.ReleasePointerCapture(e.Pointer);
        EndDrag();
        if (!zoom) return;
        double lo = Math.Min(nm, _anchorNm), hi = Math.Max(nm, _anchorNm);
        if (hi - lo < 0.01 * (_x1 - _x0)) return;   // a sliver: a click, not a zoom
        _zoomLo = lo;
        _zoomHi = hi;
        Redraw();
    }

    private void EndDrag()
    {
        foreach (var b in _bands) _canvas.Children.Remove(b);
        _bands.Clear();
        _armed = _dragging = false;
        _dragPlot = -1;
    }

    /// <summary>The matrix as shown, as a tab-separated table: wavelength, the elements normalized to M11 (m11 = 1; all 16
    /// where the fourth column was measured, NaN there at an LED solved for 12), the residual; in Difference mode each element
    /// measured − model.</summary>
    private void Copy()
    {
        var session = AppServices.Analysis;
        if (session.CurrentMueller is not { } d) return;
        var shown = new Shown(d, session.MuellerModelAtLeds, DifferenceMode);
        int cols = d.HasColumn4 ? MuellerData.AllColumns : MuellerData.Columns;
        var c = CultureInfo.CurrentCulture;
        var sb = new StringBuilder("Wavelength (nm)");
        for (int i = 0; i < MuellerData.Rows; i++)
            for (int j = 0; j < cols; j++)
                sb.Append('\t').Append(shown.What(MuellerData.ElementName(i, j)));
        sb.Append("\tResidual\r\n");
        for (int m = 0; m < d.Wavelengths.Length; m++)
        {
            sb.Append(d.Wavelengths[m].ToString("0.00", c));
            for (int i = 0; i < MuellerData.Rows; i++)
                for (int j = 0; j < cols; j++)
                    sb.Append('\t').Append(shown.Value(m, i, j).ToString("0.000000", c));
            sb.Append('\t').Append(d.Residual[m].ToString("0.000000", c)).Append("\r\n");
        }
        SetClipboard(sb.ToString());
    }

    private static void SetClipboard(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private static TextBlock Label(string text, Brush brush, double size = 11) => new() { Text = text, FontSize = size, Foreground = brush, FontFamily = FsFont };

    /// <summary>How wide <paramref name="text"/> draws in the labels' font (plus a little for font fallback).</summary>
    private static double TextWidth(string text, double size)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontFamily = FsFont };
        t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return t.DesiredSize.Width + 2;
    }

    /// <summary>A plot's title: the element's name alone, centered across <paramref name="width"/> (so nothing beside it
    /// can push it off center; trimmed only on a very narrow plot).</summary>
    private TextBlock PlaceTitle(string name, Brush brush, double left, double top, double width)
    {
        var t = Label(name, brush, 12);
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        Place(t, left, top, Math.Max(0, width), TextAlignment.Center);
        return t;
    }

    private void Place(TextBlock t, double left, double top, double width, TextAlignment align)
    {
        t.Width = width;
        t.TextAlignment = align;
        Canvas.SetLeft(t, left);
        Canvas.SetTop(t, top);
        _canvas.Children.Add(t);
    }
}
