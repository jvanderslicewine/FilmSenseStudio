#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis.Mapping;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>What the recipe editor was closed with.</summary>
public enum MapRecipeOutcome
{
    Cancel,
    Save,
    /// <summary>Saved as a new recipe (a new Id); the one edited stays as it was.</summary>
    SaveAsNew,
    Delete,
}

/// <summary>
/// Edits a mapping recipe: the scan (substrate and pattern, the instrument's Edit Scan Pattern settings, and
/// where the pattern sits), the model, the measurement (type, time, high accuracy) and what happens at each point.
/// Its scan can come from, or go to, an instrument scan pattern file; a saved recipe can also be saved as a new one
/// or deleted here (see <see cref="Outcome"/>). The preview draws the points in measurement order on the substrate,
/// the instrument's way up (+Y at the top, the flat at the bottom).
/// </summary>
public sealed partial class MapRecipeDialog : ContentDialog
{
    private readonly MapRecipe _p;
    private readonly double? _secondsPerPoint;
    private readonly Func<Task<(double X, double Y)?>>? _stagePosition;
    private List<MapPatternPoint> _points = new();
    private int _badLines;
    private bool _loading = true;

    /// <summary>The Pattern list: the instrument's patterns in its order (their type numbers), with FS Studio's sunflower after the grids.</summary>
    private static readonly MapPatternType[] PatternOrder = Enum.GetValues<MapPatternType>()
        .OrderBy(t => t == MapPatternType.Sunflower ? (int)MapPatternType.PolarGrid + 0.5 : (int)t)
        .ToArray();

    /// <summary>The edited recipe (same Id as the one passed in).</summary>
    public MapRecipe Recipe => _p;

    public MapRecipeOutcome Outcome { get; private set; }

    /// <param name="saved">An existing saved recipe: offers Save as new and Delete.</param>
    /// <param name="secondsPerPoint">From the last map run, for the time estimate; null shows none.</param>
    /// <param name="stagePosition">Reads the stage position for "Add current position"; null hides the button.</param>
    public MapRecipeDialog(MapRecipe recipe, bool saved, double? secondsPerPoint = null, Func<Task<(double X, double Y)?>>? stagePosition = null)
    {
        InitializeComponent();
        _p = recipe.Clone();
        _p.Id = recipe.Id;
        _secondsPerPoint = secondsPerPoint;
        _stagePosition = stagePosition;

        foreach (MapPatternType t in PatternOrder)
        {
            var item = new ComboBoxItem { Content = MapRecipe.PatternLabel(t) };
            if (t == MapPatternType.Sunflower)
                ToolTipService.SetToolTip(item, "Evenly spread points on a golden-angle spiral, the way the seeds sit in a sunflower: the number of points you ask for, each with the same share of the area, none lined up in rows or spokes.");
            PatternCombo.Items.Add(item);
        }
        ShiftWheel.Attach(SizeXBox, SizeYBox, HoleBox, ExclBox, TotalBox, EdgeRingBox, RotationBox, SpacingBox, Spacing2Box, FlatWidthBox, OffsetXBox, OffsetYBox, AcqBox);
        // A click selects the whole value, so typing replaces it (not the point list: a click there edits one line).
        SelectAllOnFocus.Attach(NameBox, SizeXBox, SizeYBox, HoleBox, ExclBox, TotalBox, EdgeRingBox, RotationBox, SpacingBox, Spacing2Box, FlatWidthBox, OffsetXBox, OffsetYBox, AcqBox);
        AddStageButton.Visibility = stagePosition is null ? Visibility.Collapsed : Visibility.Visible;
        if (saved) SecondaryButtonText = "Save as new";
        Show(DeleteButton, saved);
        LoadControls();
        // A new recipe opens with its name selected, so typing replaces it.
        if (!saved)
            Opened += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                NameBox.Focus(FocusState.Programmatic);
                NameBox.SelectAll();
            });
    }

    /// <summary>Sets every control from the recipe.</summary>
    private void LoadControls()
    {
        _loading = true;
        NameBox.Text = _p.Name;
        TypeCombo.SelectedIndex = (int)_p.MeasurementType;
        HighAccuracyCheck.IsChecked = _p.HighAccuracy;
        SubstrateCombo.SelectedIndex = (int)_p.Substrate;
        SizeXBox.Value = _p.SizeX;
        SizeYBox.Value = _p.SizeY;
        HoleBox.Value = _p.HoleDiameter;
        ExclBox.Value = _p.EdgeExclusion;
        PatternCombo.SelectedIndex = Array.IndexOf(PatternOrder, _p.Pattern);
        SpacingBox.Value = _p.Spacing;
        Spacing2Box.Value = _p.Spacing2;
        EdgeRingBox.Value = _p.SunflowerEdge;
        RotationBox.Value = _p.SunflowerRotation;
        // A square grid saved by points across (before the point count) opens as its point count.
        if (_p.GridPointsAcross is not null)
        {
            if (ScanPatternGenerator.ByPointsAcross(_p, out _)) _p.TotalPoints = Math.Max(1, ScanPatternGenerator.Generate(_p).Count);
            _p.GridPointsAcross = null;
        }
        ByCountCheck.IsChecked = _p.TotalPoints is not null;
        // Offered when switching to a point count: what the current spacing gives.
        TotalBox.Value = _p.TotalPoints ?? Math.Max(1, ScanPatternGenerator.Generate(_p).Count);
        FlatCheck.IsChecked = _p.HasFlat;
        FlatWidthBox.Value = _p.FlatWidth;
        PointsBox.Text = FormatPoints(_p.Points);
        OffsetCombo.SelectedIndex = (int)_p.Offset;
        OffsetXBox.Value = _p.OffsetX;
        OffsetYBox.Value = _p.OffsetY;
        ZAlignCombo.SelectedIndex = (int)_p.ZAlign;
        ImagesCheck.IsChecked = _p.SaveImages;
        AcqBox.Value = _p.AcquisitionTime;
        ReturnCheck.IsChecked = _p.ReturnToLoad;

        _loading = false;
        Refresh();
    }

    // ---------------- Instrument scan pattern files, Delete ----------------

    private static IntPtr MainHwnd() => App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    /// <summary>The scan from an instrument scan pattern file; the model, measurement and per-point options stay.</summary>
    private void ImportPattern_Click(object sender, RoutedEventArgs e)
    {
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string? path = FilmSenseStudio.Tutorial.NativeOpenFileDialog.PickFiles(MainHwnd(), start, "Import Scan Pattern", ".txt").FirstOrDefault();
        if (path is null) return;
        try
        {
            Services.LastFolder.Note(path);
            var f = ScanPatternFile.Read(path);
            ReadControls();
            if (_p.Name.Length == 0 || _p.Name.StartsWith("New recipe", StringComparison.CurrentCultureIgnoreCase)) _p.Name = f.Name;
            _p.Substrate = f.Substrate;
            _p.Pattern = f.Pattern;
            _p.SizeX = f.SizeX;
            _p.SizeY = f.SizeY;
            _p.HoleDiameter = f.HoleDiameter;
            _p.EdgeExclusion = f.EdgeExclusion;
            _p.Spacing = f.Spacing;
            _p.Spacing2 = f.Spacing2;
            _p.GridPointsAcross = null;   // the file gives a spacing
            _p.TotalPoints = null;
            ByCountCheck.IsChecked = false;
            _p.HasFlat = f.HasFlat;
            _p.FlatWidth = f.FlatWidth;
            _p.Offset = f.Offset;
            _p.OffsetX = f.OffsetX;
            _p.OffsetY = f.OffsetY;
            _p.Points = f.Points;
            _p.ShowContour = f.ShowContour;
            LoadControls();
        }
        catch (Exception ex)
        {
            ShowError(ex is System.IO.InvalidDataException ? ex.Message : $"The file could not be read: {ex.Message}");
        }
    }

    /// <summary>The scan as an instrument scan pattern file (for the instrument's own Scan Pattern list).</summary>
    private void ExportPattern_Click(object sender, RoutedEventArgs e)
    {
        NumberBoxCommit.CommitAll(this);
        Refresh();
        if (ScanPatternGenerator.Validate(_p) is { } error) { ShowError(error); return; }
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string name = new(_p.Name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        string? path = FilmSenseStudio.Tutorial.NativeOpenFileDialog.PickSaveFile(MainHwnd(), start, "Export Scan Pattern",
            name.Length > 0 ? name : "Scan pattern", ("Film Sense scan pattern", ".txt"));
        if (path is null) return;
        try
        {
            Services.LastFolder.Note(path);
            ScanPatternFile.Write(path, _p);
        }
        catch (Exception ex)
        {
            ShowError($"The file could not be written: {ex.Message}");
        }
    }

    /// <summary>Closes for the caller to confirm and delete the recipe.</summary>
    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        Outcome = MapRecipeOutcome.Delete;
        Hide();
    }

    // ---------------- Change handlers ----------------

    // The name changes nothing in the scan: no new points (a large grid set by its point count takes a moment to solve).
    private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        _p.Name = NameBox.Text.Trim();
        ErrorText.Visibility = Visibility.Collapsed;
    }
    private void Combo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Switching to the sunflower starts from the number of points shown now, as switching a grid to a point count does.
        if (!_loading && ReferenceEquals(sender, PatternCombo) && _p.Pattern != MapPatternType.Sunflower
            && PatternOrder[Math.Max(0, PatternCombo.SelectedIndex)] == MapPatternType.Sunflower
            && !ScanPatternGenerator.ByTotal(_p, out _) && _points.Count > 0)
            TotalBox.Value = _points.Count;
        Refresh();
    }

    private void ByCountCheck_Click(object sender, RoutedEventArgs e)
    {
        // Switching to a point count starts from the points the spacing gives now.
        if (ByCountCheck.IsChecked == true && _p.TotalPoints is null) TotalBox.Value = Math.Max(1, _points.Count);
        Refresh();
    }
    private void Number_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs e) => Refresh();
    private void Check_Click(object sender, RoutedEventArgs e) => Refresh();
    private void PointsBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();
    private void PreviewCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private async void AddStageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_stagePosition is null) return;
        // The run adds the recipe's origin to every point, so a stage position goes in relative to it. With the first
        // point at the current stage position only the points' places relative to each other count, which stage
        // positions keep; a center at wherever the stage is when Measure is pressed isn't known yet.
        if (_p.Offset == MapPatternOffset.CenterAtCurrentPosition)
        {
            PointsStatus.Text = "Stage positions can't be added while the offset is Center at the current stage position.";
            return;
        }
        var (ox, oy) = _p.Offset == MapPatternOffset.Custom ? (_p.OffsetX, _p.OffsetY) : (0.0, 0.0);
        if (!double.IsFinite(ox) || !double.IsFinite(oy))
        {
            PointsStatus.Text = "Enter the origin's X and Y first.";
            return;
        }
        AddStageButton.IsEnabled = false;
        try
        {
            if (await _stagePosition() is { } pos)
            {
                string line = FormatPoint(pos.X - ox, pos.Y - oy);
                string text = PointsBox.Text.TrimEnd('\r', '\n', ' ');
                PointsBox.Text = text.Length == 0 ? line : text + "\r" + line;
            }
            else
            {
                PointsStatus.Text = "The stage position could not be read.";
            }
        }
        finally
        {
            AddStageButton.IsEnabled = true;
        }
    }

    // ---------------- Model ----------------

    private void ModelMenu_Opening(object sender, object e)
    {
        if (ModelPrebuilt.Items.Count > 0) return;
        foreach (string name in Analysis.PrebuiltModels.Names)
        {
            var item = new MenuFlyoutItem { Text = name };
            item.Click += (_, _) => TrySetModel(() => Analysis.PrebuiltModels.Build(name), name);
            ModelPrebuilt.Items.Add(item);
        }
    }

    private void ModelAnalysis_Click(object sender, RoutedEventArgs e)
    {
        var session = Services.AppServices.Analysis;
        if ((session.Model?.Layers.Count ?? 0) == 0) { ShowError("There is no model in Analysis."); return; }
        _p.ModelJson = session.ModelToJson();
        _p.ModelName = null;   // shown as "Current"
        Refresh();
    }

    private void ModelFile_Click(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        string start = Services.LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string? path = FilmSenseStudio.Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Open Model", ".mod", ".json", ".txt").FirstOrDefault();
        if (path is null) return;
        Services.LastFolder.Note(path);
        TrySetModel(() => Analysis.FsModelFile.IsFsModel(path)
                ? Analysis.FsModelImporter.Import(path, Analysis.MaterialLibrary.SearchFolders).Model
                : Analysis.AnalysisSession.ModelFromJson(System.IO.File.ReadAllText(path)),
            System.IO.Path.GetFileNameWithoutExtension(path));
    }

    private void ModelNone_Click(object sender, RoutedEventArgs e)
    {
        _p.ModelJson = null;
        _p.ModelName = null;
        Refresh();
    }

    private void TrySetModel(Func<Model.ModelObject> build, string name)
    {
        try
        {
            _p.ModelJson = Analysis.AnalysisSession.ModelToJson(build());
            _p.ModelName = name;
            Refresh();
        }
        catch (Exception ex)
        {
            ShowError($"The model could not be opened: {ex.Message}");
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void Dialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args) =>
        Validate(args, MapRecipeOutcome.Save);

    private void Dialog_SecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args) =>
        Validate(args, MapRecipeOutcome.SaveAsNew);

    /// <summary>Closes with <paramref name="outcome"/> when the recipe is complete; otherwise says what is missing and stays open.</summary>
    private void Validate(ContentDialogButtonClickEventArgs args, MapRecipeOutcome outcome)
    {
        NumberBoxCommit.CommitAll(this);
        Refresh();
        // Still the name a new recipe starts with ("New recipe", "New recipe (2)": UniqueName's): the name was forgotten.
        bool unnamed = string.IsNullOrWhiteSpace(_p.Name)
            || System.Text.RegularExpressions.Regex.IsMatch(_p.Name, @"^New recipe( \(\d+\))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string? error = unnamed ? "Give the recipe a name."
            : !(_p.AcquisitionTime > 0) ? "Enter the acquisition time."
            : _p.Offset == MapPatternOffset.Custom && !(double.IsFinite(_p.OffsetX) && double.IsFinite(_p.OffsetY)) ? "Enter the origin's X and Y."
            : ScanPatternGenerator.Validate(_p);
        if (error is null && _p.Pattern == MapPatternType.DiscretePoints && _badLines > 0)
            error = $"{_badLines} line{(_badLines == 1 ? "" : "s")} in the point list {(_badLines == 1 ? "is" : "are")} not \"x, y\".";
        // The outcome is set only when the recipe is complete: the callers read it, so a Cancel after a refused Save saves nothing.
        if (error is null)
        {
            Outcome = outcome;
            return;
        }
        ErrorText.Text = error;
        ErrorText.Visibility = Visibility.Visible;
        args.Cancel = true;
        if (unnamed)
        {
            NameBox.Focus(FocusState.Programmatic);
            NameBox.SelectAll();
        }
    }

    // ---------------- Read controls, update fields and preview ----------------

    private void Refresh()
    {
        if (_loading) return;
        ReadControls();
        UpdateFields();
        ErrorText.Visibility = Visibility.Collapsed;
        _points = ScanPatternGenerator.Generate(_p);
        UpdateSummaries();
        Redraw();
    }

    private void ReadControls()
    {
        _p.Name = NameBox.Text.Trim();
        _p.Substrate = SubstrateCombo.SelectedIndex == 1 ? MapSubstrate.Rectangle : MapSubstrate.Circle;
        _p.Pattern = PatternOrder[Math.Max(0, PatternCombo.SelectedIndex)];
        _p.SizeX = Num(SizeXBox, _p.SizeX);
        _p.SizeY = Num(SizeYBox, _p.SizeY);
        _p.HoleDiameter = Num(HoleBox, _p.HoleDiameter, HoleRow);
        _p.EdgeExclusion = Num(ExclBox, _p.EdgeExclusion);
        _p.Spacing = Num(SpacingBox, _p.Spacing);
        bool sunflower = _p.Pattern == MapPatternType.Sunflower;   // always set by its number of points
        if (sunflower || _p.Pattern is MapPatternType.SquareGrid or MapPatternType.RectangularGrid or MapPatternType.PolarGrid)
        {
            if (sunflower || ByCountCheck.IsChecked == true)
            {
                double a = TotalBox.Value;
                int whole = double.IsFinite(a) ? (int)Math.Clamp(Math.Round(a), 0, ScanPatternGenerator.MaxPoints) : 0;
                if (double.IsFinite(a) && whole != a) TotalBox.Value = whole;   // whole points only
                _p.TotalPoints = whole;
            }
            else
            {
                _p.TotalPoints = null;
            }
        }
        _p.Spacing2 = Num(Spacing2Box, _p.Spacing2);
        _p.SunflowerEdge = Num(EdgeRingBox, _p.SunflowerEdge, SunflowerRow);
        _p.SunflowerRotation = Num(RotationBox, _p.SunflowerRotation, SunflowerRow);
        _p.HasFlat = FlatCheck.IsChecked == true;
        _p.FlatWidth = Num(FlatWidthBox, _p.FlatWidth, FlatRow);
        _p.Offset = (MapPatternOffset)Math.Max(0, OffsetCombo.SelectedIndex);
        _p.OffsetX = Num(OffsetXBox, _p.OffsetX, CustomOffsetRow);
        _p.OffsetY = Num(OffsetYBox, _p.OffsetY, CustomOffsetRow);
        _p.ZAlign = (MapZAlign)Math.Max(0, ZAlignCombo.SelectedIndex);
        _p.SaveImages = ImagesCheck.IsChecked == true;
        _p.MeasurementType = TypeCombo.SelectedIndex == 1 ? MapMeasurementType.TransmissionIntensity : MapMeasurementType.Ellipsometry;
        _p.AcquisitionTime = Num(AcqBox, _p.AcquisitionTime);
        _p.HighAccuracy = HighAccuracyCheck.IsChecked == true;
        _p.ReturnToLoad = ReturnCheck.IsChecked == true;
        if (_p.Pattern == MapPatternType.DiscretePoints) _p.Points = ParsePoints(PointsBox.Text, out _badLines);
    }

    /// <summary>
    /// A cleared box that is hidden (itself or its <paramref name="row"/>) keeps the last value, 0 if that was cleared too,
    /// so it can neither block Save nor keep the recipe from being written (its file can't hold an empty number).
    /// </summary>
    private static double Num(NumberBox box, double old, FrameworkElement? row = null) =>
        double.IsNaN(box.Value) && (box.Visibility != Visibility.Visible || row is { Visibility: not Visibility.Visible })
            ? (double.IsNaN(old) ? 0 : old)
            : box.Value;

    private void UpdateFields()
    {
        bool circle = _p.Substrate == MapSubstrate.Circle;
        var t = _p.Pattern;
        bool discrete = t == MapPatternType.DiscretePoints;

        SizeXBox.Header = circle ? "Diameter (mm)" : "Width (mm)";
        Show(SizeYBox, !circle);
        Show(HoleRow, circle && t == MapPatternType.PolarGrid);
        bool grid = t is MapPatternType.SquareGrid or MapPatternType.RectangularGrid or MapPatternType.PolarGrid;
        bool sunflower = t == MapPatternType.Sunflower;
        bool byCount = grid && ByCountCheck.IsChecked == true;
        // The sunflower is always set by its number of points: that box alone, at the left, over its own two.
        Show(GridByRow, grid || sunflower);
        Show(ByCountCheck, grid);
        Show(TotalBox, byCount || sunflower);
        Grid.SetColumn(TotalBox, sunflower ? 0 : 1);
        Show(SunflowerRow, sunflower);
        Show(SpacingBox, t < MapPatternType.Points25 && !byCount);
        SpacingBox.Header = t switch
        {
            MapPatternType.RectangularGrid => "X spacing (mm)",
            MapPatternType.PolarGrid => "R spacing (mm)",
            _ => "Point spacing (mm)",
        };
        Show(Spacing2Box, t is MapPatternType.RectangularGrid or MapPatternType.PolarGrid && !byCount);
        Spacing2Box.Header = t == MapPatternType.PolarGrid ? "θ increment (°)" : "Y spacing (mm)";
        Show(FlatRow, circle && !discrete);
        FlatWidthBox.IsEnabled = _p.HasFlat;
        Show(DiscretePanel, discrete);
        Show(CustomOffsetRow, _p.Offset == MapPatternOffset.Custom);
    }

    private static void Show(FrameworkElement el, bool on) => el.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateSummaries()
    {
        // Without a model of its own the recipe fits with the one in Analysis.
        ModelText.Text = _p.ModelName is { Length: > 0 } name ? name : "Current";   // user: the default reads Current

        if (_p.Pattern == MapPatternType.DiscretePoints)
            PointsStatus.Text = _badLines > 0 ? $"{_badLines} line{(_badLines == 1 ? "" : "s")} not read" : string.Empty;

        string? invalid = ScanPatternGenerator.Validate(_p);
        var sb = new StringBuilder();
        if (invalid is not null && _p.Pattern != MapPatternType.DiscretePoints)
        {
            sb.Append(invalid);
        }
        else
        {
            int n = _points.Count;
            sb.Append(n == 1 ? "1 point" : $"{n:N0} points");
            bool byTotal = ScanPatternGenerator.ByTotal(_p, out int total);
            if (byTotal && total > 1)
            {
                var solved = ScanPatternGenerator.SolveTotal(_p);
                string step = solved.Spacing.ToString("0.###", CultureInfo.CurrentCulture);
                if (_p.Pattern == MapPatternType.Sunflower)
                {
                    // The mean distance to the nearest neighbor: one decimal says "about".
                    if (n > 1) sb.Append($" · neighbors about {solved.Spacing.ToString("0.#", CultureInfo.CurrentCulture)} mm apart");
                    if (solved.EdgePoints > 0) sb.Append($" · {solved.EdgePoints} on the edge exclusion");
                }
                else
                {
                    sb.Append(_p.Pattern == MapPatternType.PolarGrid ? $" · rings {step} mm apart" : $" · spacing {step} mm in X and Y");
                }
            }
            if (_secondsPerPoint is double spp && n > 0)
                sb.Append($" · about {Duration(n * spp)} (at {spp:0} s per point, from the last map)");
            // A pattern set by its spacing that ran into the limit (one set by its number of points has what was asked for).
            if (n >= ScanPatternGenerator.MaxPoints && !byTotal)
                sb.Append($". The instrument stops at {ScanPatternGenerator.MaxPoints:N0}: increase the spacing.");
            int outside = _points.Count(q => !OnSubstrate(q));
            if (outside > 0) sb.Append($". {outside} {(outside == 1 ? "is" : "are")} off the substrate (red).");
        }
        CountText.Text = sb.ToString();
    }

    private bool OnSubstrate(MapPatternPoint q) =>
        _p.Substrate == MapSubstrate.Circle
            ? Math.Sqrt(q.X * q.X + q.Y * q.Y) <= .5 * _p.SizeX + 1e-6
            : Math.Abs(q.X) <= .5 * _p.SizeX + 1e-6 && Math.Abs(q.Y) <= .5 * _p.SizeY + 1e-6;

    private static string Duration(double s) =>
        s < 90 ? $"{s:0} s" : s < 5400 ? $"{s / 60:0} min" : $"{s / 3600:0.#} h";

    // ---------------- Preview ----------------

    private void Redraw()
    {
        var c = PreviewCanvas;
        c.Children.Clear();
        double w = c.ActualWidth, h = c.ActualHeight;
        if (_loading || w < 20 || h < 20) return;

        bool circle = _p.Substrate == MapSubstrate.Circle;
        double sx = _p.SizeX > 0 ? _p.SizeX : 1;
        double sy = circle ? sx : _p.SizeY > 0 ? _p.SizeY : sx;
        // Discrete points may sit off the substrate: fit them too.
        double ex = .5 * sx, ey = .5 * sy;
        foreach (var q in _points) { ex = Math.Max(ex, Math.Abs(q.X)); ey = Math.Max(ey, Math.Abs(q.Y)); }
        double scale = 0.9 * Math.Min(.5 * w / ex, .5 * h / ey);
        double cx = .5 * w, cy = .5 * h;
        double X(double x) => cx + scale * x;
        double Y(double y) => cy - scale * y;

        var outline = Brush("TextFillColorTertiaryBrush");
        Shape substrate = circle ? new Ellipse() : new Rectangle();
        substrate.Width = scale * sx;
        substrate.Height = scale * sy;
        substrate.Fill = Brush("ControlFillColorSecondaryBrush");
        substrate.Stroke = outline;
        substrate.StrokeThickness = 1;
        Place(substrate, X(-.5 * sx), Y(.5 * sy));

        // The edge exclusion, and the flat's exclusion line.
        double excl = _p.EdgeExclusion;
        if (_p.Pattern != MapPatternType.DiscretePoints && excl > 0 && excl < .5 * Math.Min(sx, sy))
        {
            Shape inner = circle ? new Ellipse() : new Rectangle();
            inner.Width = scale * (sx - 2 * excl);
            inner.Height = scale * (sy - 2 * excl);
            inner.Stroke = outline;
            inner.StrokeThickness = 1;
            inner.StrokeDashArray = new DoubleCollection { 4, 3 };
            Place(inner, X(-.5 * sx + excl), Y(.5 * sy - excl));
        }
        if (circle && _p.HasFlat && _p.Pattern != MapPatternType.DiscretePoints)
        {
            double fy = -(.5 * sx - excl - _p.FlatWidth);
            if (Math.Abs(fy) < .5 * sx)
            {
                double half = Math.Sqrt(.25 * sx * sx - fy * fy);
                c.Children.Add(new Line
                {
                    X1 = X(-half), Y1 = Y(fy), X2 = X(half), Y2 = Y(fy),
                    Stroke = outline, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 },
                });
            }
        }

        if (_points.Count == 0) return;

        // The path in measurement order, then the points; the first one larger, in green.
        if (_points.Count > 1 && _points.Count <= 2000)
        {
            var path = new Polyline { Stroke = Brush("TextFillColorDisabledBrush"), StrokeThickness = 1 };
            foreach (var q in _points) path.Points.Add(new Windows.Foundation.Point(X(q.X), Y(q.Y)));
            c.Children.Add(path);
        }
        double dot = Math.Clamp(scale * Math.Min(sx, sy) / Math.Sqrt(_points.Count) * 0.22, 2.5, 8);
        var on = Brush("AccentFillColorDefaultBrush");
        var off = Brush("SystemFillColorCriticalBrush");
        for (int i = _points.Count - 1; i >= 0; i--)
        {
            var q = _points[i];
            double d = i == 0 ? dot * 1.8 : dot;
            var e = new Ellipse
            {
                Width = d,
                Height = d,
                Fill = i == 0 ? Brush("SystemFillColorSuccessBrush") : OnSubstrate(q) ? on : off,
            };
            ToolTipService.SetToolTip(e, $"#{i + 1}  ({Mm(q.X)}, {Mm(q.Y)}) mm");
            Place(e, X(q.X) - .5 * d, Y(q.Y) - .5 * d);
        }
    }

    private void Place(UIElement el, double left, double top)
    {
        Canvas.SetLeft(el, left);
        Canvas.SetTop(el, top);
        PreviewCanvas.Children.Add(el);
    }

    private static Brush Brush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    // ---------------- Point list text ----------------

    private static string Mm(double v) => v.ToString("0.##", CultureInfo.CurrentCulture);

    private static string FormatPoint(double x, double y) =>
        $"{x.ToString("0.###", CultureInfo.InvariantCulture)}, {y.ToString("0.###", CultureInfo.InvariantCulture)}";

    private static string FormatPoints(IEnumerable<MapPatternPoint> pts) =>
        string.Join("\r", pts.Select(q => FormatPoint(q.X, q.Y)));

    /// <summary>
    /// "x, y", "x y", "x;y" or tab-separated (a spreadsheet paste) per line. Tabs, semicolons and spaces split
    /// first so a decimal comma still reads; otherwise a comma separates.
    /// </summary>
    private static List<MapPatternPoint> ParsePoints(string text, out int bad)
    {
        var list = new List<MapPatternPoint>();
        bad = 0;
        foreach (string raw in text.Split('\r', '\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            string[] f = line.Split(new[] { '\t', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.TrimEnd(',')).Where(s => s.Length > 0).ToArray();
            if (f.Length != 2) f = line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (f.Length == 2 && Parse(f[0]) is double x && Parse(f[1]) is double y) list.Add(new MapPatternPoint(x, y));
            else bad++;
        }
        return list;
    }

    private static double? Parse(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v
        : double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out v) && double.IsFinite(v) ? v
        : null;
}
