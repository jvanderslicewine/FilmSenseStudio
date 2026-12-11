using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Services;
using FilmSenseStudio.Views.Panels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using State = FilmSenseStudio.ViewModels.DataExportState;

namespace FilmSenseStudio.Views;

/// <summary>
/// Data Export: several datasets (Single Point measurements, or maps with the same points) re-analyzed with one model -
/// the Analysis window's or a model file's - or listed with what the map files store. The results are a table with its
/// statistics (mean, standard deviation, minimum, maximum, range), a plot with a chosen X axis (the sample names
/// first; for maps each selected point or their average), and for maps the map with the points compared; the table
/// goes to the clipboard or a CSV file. The contents live in
/// <see cref="ViewModels.DataExportState"/>, so they are still here after a visit to another page.
/// </summary>
public sealed partial class DataExportPage : Page
{
    // The Graphs panel's series colors.
    private static readonly Color[] Palette =
    {
        Colors.DeepSkyBlue, Colors.Orange, Colors.MediumSpringGreen, Colors.Violet, Colors.Gold,
        Colors.Tomato, Colors.Aquamarine, Colors.HotPink,
    };

    private const double ModelPictureScale = 0.74;   // the Analysis panel's stack, to fit the left column

    private bool _refreshing;          // the controls are being set from the state: their change events do nothing
    private bool _refreshQueued;
    private bool _modelRefreshQueued;
    private ExportTable? _table;       // the table on screen (what Copy and Export write)

    public DataExportPage()
    {
        InitializeComponent();
        PointMap.SelectionRequested += PointMap_SelectionRequested;
        Loaded += (_, _) =>
        {
            State.Changed += OnStateChanged;
            AppServices.Analysis.ModelChanged += OnAnalysisModelChanged;
            RefreshAll();
        };
        Unloaded += (_, _) =>
        {
            State.Changed -= OnStateChanged;
            AppServices.Analysis.ModelChanged -= OnAnalysisModelChanged;
        };
    }

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>The state changed. A full redraw rebuilds the dataset rows, so it runs after the click that caused it
    /// has returned (a row is never rebuilt inside its own event), once for however many changes came together.</summary>
    private void OnStateChanged(bool progressOnly)
    {
        if (progressOnly)
        {
            RefreshRun();
            return;
        }

        if (_refreshQueued) return;
        _refreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _refreshQueued = false;
            RefreshAll();
        });
    }

    /// <summary>The Analysis window's model changed (a fit ended there): the picture of the current model follows.</summary>
    private void OnAnalysisModelChanged(object? sender, EventArgs e)
    {
        if (State.ModelChoice != ViewModels.ExportModelChoice.Current || _modelRefreshQueued) return;
        _modelRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _modelRefreshQueued = false;
            RefreshModel();
        });
    }

    // ---- Refresh ----------------------------------------------------------------------------------------------

    private void RefreshAll()
    {
        _refreshing = true;
        try
        {
            State.SettleChoices();
            RefreshDatasets();
            RefreshModel();
            RefreshRun();
            RefreshResults();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void RefreshDatasets()
    {
        var set = State.Set;
        EmptyHint.Visibility = set.Datasets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DatasetPanel.Children.Clear();
        var shown = set.IsMaps ? State.ShownMap : null;
        foreach (var d in set.Datasets) DatasetPanel.Children.Add(DatasetRow(d, ReferenceEquals(d, shown)));
    }

    /// <summary>One dataset: its tick (in the table and statistics), its name, and a button that takes it out. A map's
    /// name is also a button: its values color the map.</summary>
    private FrameworkElement DatasetRow(ExportDataset d, bool isShown)
    {
        var grid = new Grid { ColumnSpacing = 2 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tick = new CheckBox { IsChecked = d.Included, MinWidth = 0, Padding = new Thickness(0), IsEnabled = !State.IsRunning };
        ToolTipService.SetToolTip(tick, "In the table, the plot and the statistics");
        tick.Checked += (_, _) => State.SetIncluded(d, true);
        tick.Unchecked += (_, _) => State.SetIncluded(d, false);
        grid.Children.Add(tick);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = d.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = isShown ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        });
        if (d.Error != null)
            text.Children.Add(new TextBlock
            {
                Text = d.Error,
                FontSize = 11,
                Foreground = ThemeBrush("SystemFillColorCriticalBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        string tip = d.Source + (d.Map != null ? $"\n{d.Map.Points.Count} points" : string.Empty) + (d.Error != null ? $"\n{d.Error}" : string.Empty);

        FrameworkElement name = text;
        if (d.Map != null)
        {
            // A map's name shows that map: a flat button, so it works by keyboard too.
            var show = new Button
            {
                Content = text,
                Padding = new Thickness(4, 3, 4, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
            };
            show.Click += (_, _) =>
            {
                State.Shown = d;
                OnStateChanged(progressOnly: false);
            };
            tip += "\nClick to show this map";
            name = show;
        }
        else
        {
            text.Margin = new Thickness(4, 3, 4, 3);
        }

        ToolTipService.SetToolTip(name, tip);
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        var remove = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 10 },
            Padding = new Thickness(6),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            IsEnabled = !State.IsRunning,
        };
        ToolTipService.SetToolTip(remove, "Take it out of the list");
        remove.Click += (_, _) => State.Remove(d);
        Grid.SetColumn(remove, 2);
        grid.Children.Add(remove);
        return grid;
    }

    private void RefreshModel()
    {
        bool was = _refreshing;
        _refreshing = true;
        try
        {
            var choice = State.ModelChoice;
            SavedRadio.IsEnabled = State.Set.IsMaps;
            ModelChoiceBox.SelectedIndex = (int)choice;
            FileModelRow.Visibility = choice == ViewModels.ExportModelChoice.File ? Visibility.Visible : Visibility.Collapsed;
            FileModelNameText.Text = State.FileModelName ?? string.Empty;
            ToolTipService.SetToolTip(FileModelNameText, State.FileModelName);

            Model.ModelObject? model = null;
            string note;
            switch (choice)
            {
                case ViewModels.ExportModelChoice.Saved:
                    note = "The results each map file stores, as its own analysis left them. Nothing is fitted.";
                    break;
                case ViewModels.ExportModelChoice.File:
                    model = State.FileModel;
                    note = model == null ? "Open a model file." : "Every dataset is fitted from these values, on every wavelength.";
                    break;
                default:
                    var setup = AppServices.Analysis.CurrentBatchSetup(out string why);
                    model = setup?.Model;
                    string window = ViewModels.DataExportState.WindowText(setup?.Range);
                    note = setup == null ? why
                        : "Every dataset is fitted from these values" + (window.Length > 0 ? $", on the Analysis window's range{window}." : ", on every wavelength.");
                    break;
            }

            ModelNote.Text = note;
            ModelPictureHost.Child = null;
            if (model != null)
            {
                try
                {
                    ModelPictureHost.Child = ModelStackPicture.Build(model, ModelPictureScale, ModelStackPicture.AppLook);
                }
                catch (Exception ex)
                {
                    AppLog.Error("Data Export: the model picture could not be drawn", ex);
                }
            }
        }
        finally
        {
            _refreshing = was;
        }
    }

    /// <summary>The Analyze / Cancel buttons, the progress of a running analysis, and the status line.</summary>
    private void RefreshRun()
    {
        bool running = State.IsRunning;
        AnalyzeButton.IsEnabled = !running;
        CancelButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        RunProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        RunProgress.Value = State.Progress;
        AddFilesButton.IsEnabled = AddHistoryButton.IsEnabled = ClearButton.IsEnabled = !running;
        OpenModelButton.IsEnabled = ModelChoiceBox.IsEnabled = !running;

        StatusText.Text = running ? State.ProgressText : State.Status;
        StatusText.Foreground = ThemeBrush(!running && State.StatusIsError ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
        StatusText.Visibility = StatusText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The results alone (a choice or the selected points changed): the datasets and the model stay as drawn.</summary>
    private void RefreshResultsOnly(bool mapPicture = true)
    {
        _refreshing = true;
        try
        {
            State.SettleChoices();
            RefreshResults(mapPicture);
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>The parameter and X-axis lists, the map, the plot and the table.</summary>
    /// <param name="mapPicture">False when only the selected points changed: the map keeps its picture.</param>
    private void RefreshResults(bool mapPicture = true)
    {
        var set = State.Set;
        bool maps = set.IsMaps;
        var keys = set.ResultKeys();
        bool any = keys.Count > 0;

        var columns = set.ColumnsFor(keys);
        ParameterBox.ItemsSource = columns.Select(c => c.Title).ToList();
        ParameterBox.SelectedIndex = State.Parameter == null ? -1 : keys.IndexOf(State.Parameter);
        ParameterBox.IsEnabled = any;
        var xChoices = set.XChoices();
        XAxisBox.ItemsSource = xChoices.Select(c => c.Title).ToList();
        XAxisBox.SelectedIndex = xChoices.FindIndex(c => c.Key == State.XAxis);
        XAxisBox.IsEnabled = any;
        // Maps: the average of the selected points, where the X axis is not the points themselves.
        AverageBox.Visibility = maps ? Visibility.Visible : Visibility.Collapsed;
        AverageBox.IsEnabled = any && set.CanAverage(State.XAxis);
        AverageBox.IsChecked = State.PlotAverage;

        // The map: the first map's points, colored by the shown dataset's values of the parameter.
        MapColumn.Width = maps ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PointMap.Visibility = maps ? Visibility.Visible : Visibility.Collapsed;
        PointButtons.Visibility = maps ? Visibility.Visible : Visibility.Collapsed;
        if (maps)
        {
            var reference = set.ReferenceMap!;
            var shown = State.ShownMap;
            int n = reference.Points.Count;
            var values = Enumerable.Repeat(double.NaN, n).ToArray();
            string title = shown?.Name ?? set.Datasets[0].Name;
            // A line scan has no area to color: its points are drawn plain.
            if (shown != null && State.Parameter != null && !reference.IsLineScan)
            {
                values = set.MapValues(shown, State.Parameter);
                if (values.Any(double.IsFinite)) title += "  ·  " + set.ColumnFor(State.Parameter).Title;
            }

            if (mapPicture) PointMap.SetData(reference, values, title);
            PointMap.SetSelection(State.SelectedPoints);
            PointCountText.Text = $"{State.SelectedPoints.Count} of {n} points";
        }
        else if (mapPicture)
        {
            PointMap.SetData(null, null, null);
        }

        // The plot: measured results are markers, never joined by lines. Against the sample names the X axis carries
        // the names.
        var plotted = State.Parameter == null
            ? new List<ExportPlotSeries>()
            : set.PlotSeries(State.XAxis, State.Parameter, State.SelectedPoints, State.PlotAverage);
        string yTitle = State.Parameter == null ? string.Empty : set.ColumnFor(State.Parameter).Title;
        ResultPlot.XNames.Clear();
        if (State.Parameter != null) ResultPlot.XNames.AddRange(set.PlotNames(State.XAxis));
        ResultPlot.SetSeriesAndRedraw(
            plotted.Select((s, i) => new PlotSeries
            {
                X = s.X,
                Y = s.Y,
                Name = s.Name,
                YAxisLabel = yTitle,
                Color = Palette[i % Palette.Length],
                IsScatter = true,
                MarkerSize = 8,
            }),
            any ? set.AxisTitle(State.XAxis) : string.Empty,
            yTitle);

        // The table.
        _table = !any ? null
            : !maps ? set.PointTable()
            : State.Parameter != null ? set.MapTable(State.Parameter, State.SelectedPoints)
            : null;
        BuildTable(_table);
        string noteTail = maps && State.Parameter != null && any ? "  ·  " + set.ColumnFor(State.Parameter).Title : string.Empty;
        ResultsNoteText.Text = State.ResultsNote.Length > 0 ? State.ResultsNote + noteTail : string.Empty;
        CopyButton.IsEnabled = ExportButton.IsEnabled = _table is { Rows.Count: > 0 };
        TableEmptyText.Text = set.Datasets.Count == 0 ? "Add data, choose the model and press Analyze."
            : !any ? "Press Analyze to list the results."
            : _table is { Rows.Count: 0 } ? (maps ? "Click points on the map to compare them." : "Tick a dataset to list it.")
            : string.Empty;
    }

    // ---- The table --------------------------------------------------------------------------------------------

    private const double LabelWidth = 230;
    private const double ValueWidth = 118;

    /// <summary>
    /// Draws the table: the header, the statistics rows (kept at the top, in view however long the table is), a
    /// rule, then the rows. A long table shows its first rows only; Copy and Export write all of them.
    /// </summary>
    private void BuildTable(ExportTable? t)
    {
        TableGrid.Children.Clear();
        TableGrid.ColumnDefinitions.Clear();
        TableGrid.RowDefinitions.Clear();
        TableMoreText.Visibility = Visibility.Collapsed;
        if (t == null || t.Rows.Count == 0) return;

        int columns = t.Columns.Count;
        int shownRows = Math.Min(t.Rows.Count, Math.Clamp(6000 / (columns + 1), 20, 500));
        TableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(t.InfoColumns > 0 ? 70 : LabelWidth) });
        for (int c = 0; c < columns; c++)
            TableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(c < t.InfoColumns ? 80 : ValueWidth) });
        int statistics = ExportTable.StatisticNames.Count;
        for (int r = 0; r < 2 + statistics + shownRows; r++)
            TableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBlock Add(string text, int col, int row, bool header = false, bool right = false, string? tip = null)
        {
            var cell = ProductionTables.Cell(text, col, row, header);
            cell.TextTrimming = TextTrimming.CharacterEllipsis;
            if (right) cell.HorizontalAlignment = HorizontalAlignment.Right;
            if (!string.IsNullOrEmpty(tip)) ToolTipService.SetToolTip(cell, tip);
            TableGrid.Children.Add(cell);
            return cell;
        }

        string Number(double v, int col) => !double.IsFinite(v) ? string.Empty
            : col < t.InfoColumns ? (v + 0.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
            : UnitConverter.FormatResultValue(v);

        Add(t.Corner, 0, 0, header: true);
        for (int c = 0; c < columns; c++)
            Add(t.Columns[c], c + 1, 0, header: true, right: true,
                tip: string.IsNullOrEmpty(t.ColumnToolTips[c]) ? t.Columns[c] : $"{t.Columns[c]}\n{t.ColumnToolTips[c]}");

        for (int s = 0; s < statistics; s++)
        {
            Add(ExportTable.StatisticNames[s], 0, 1 + s, header: true);
            for (int c = t.InfoColumns; c < columns; c++)
                Add(Number(t.Statistics[s][c], c), c + 1, 1 + s, right: true).FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }

        var rule = new Border { Height = 1, Margin = new Thickness(0, 3, 0, 3), Background = ThemeBrush("CardStrokeColorDefaultBrush") };
        Grid.SetRow(rule, 1 + statistics);
        Grid.SetColumnSpan(rule, columns + 1);
        TableGrid.Children.Add(rule);

        for (int r = 0; r < shownRows; r++)
        {
            int row = 2 + statistics + r;
            Add(t.RowLabels[r], 0, row, tip: t.RowLabels[r]).FontFamily = FontFamily.XamlAutoFontFamily;
            for (int c = 0; c < columns; c++)
                Add(Number(t.Rows[r][c], c), c + 1, row, right: true);
        }

        if (shownRows < t.Rows.Count)
        {
            TableMoreText.Text = $"The first {shownRows} of {t.Rows.Count} rows are shown. The statistics are over all of them, and Copy and Export write all of them.";
            TableMoreText.Visibility = Visibility.Visible;
        }
    }

    // ---- Data -------------------------------------------------------------------------------------------------

    private static IntPtr MainHwnd() =>
        App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    private static string StartFolder() =>
        LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var paths = Tutorial.NativeOpenFileDialog.PickFiles(MainHwnd(), StartFolder(), "Add data", ".fs", ".txt", ".dat", ".bin");
        if (paths.Length == 0) return;
        LastFolder.Note(paths[0]);
        await State.AddFilesAsync(paths);
    }

    /// <summary>The measurement history's Single Point measurements and maps (the kind the list already holds), newest
    /// first, to tick.</summary>
    private async void AddHistory_Click(object sender, RoutedEventArgs e)
    {
        var set = State.Set;
        var entries = MeasurementLog.List()
            .Where(x => x.Kind == "Map" ? set.Datasets.Count == 0 || set.IsMaps
                : x.Kind == "Single Point" && (set.Datasets.Count == 0 || !set.IsMaps))
            .OrderByDescending(x => x.Time)
            .ToList();

        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 420, MinWidth = 380 };
        foreach (var entry in entries)
        {
            var item = new ViewModels.MeasurementLogItem(entry);
            var text = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
            text.Children.Add(new TextBlock { Text = entry.Name ?? $"{entry.Time:yyyy-MM-dd HH:mm:ss}  ·  {entry.Kind}" });
            text.Children.Add(new TextBlock { Text = item.Subtitle, FontSize = 11, Foreground = ThemeBrush("TextFillColorSecondaryBrush") });
            list.Items.Add(new ListViewItem { Content = text, Tag = entry });
        }

        object content = entries.Count > 0 ? list : new TextBlock
        {
            Text = set.Datasets.Count == 0 ? "The measurement history holds no Single Point measurement or map."
                : set.IsMaps ? "The measurement history holds no map." : "The measurement history holds no Single Point measurement.",
            TextWrapping = TextWrapping.Wrap,
        };
        var dialog = new ContentDialog
        {
            Title = "Add from the measurement history",
            Content = content,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = entries.Count > 0,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // Oldest first (the order they were measured in), whatever order they were ticked in.
        var chosen = list.SelectedItems.OfType<ListViewItem>().Select(i => i.Tag).OfType<MeasurementLogEntry>().ToHashSet();
        await State.AddHistoryAsync(entries.Where(chosen.Contains).Reverse());
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => State.Clear();

    // ---- Model ------------------------------------------------------------------------------------------------

    private void ModelChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || ModelChoiceBox.SelectedIndex < 0) return;
        State.ModelChoice = (ViewModels.ExportModelChoice)ModelChoiceBox.SelectedIndex;
        RefreshModel();
    }

    private void OpenModel_Click(object sender, RoutedEventArgs e)
    {
        string? path = Tutorial.NativeOpenFileDialog.PickFiles(MainHwnd(), StartFolder(), "Open Model", ".mod", ".json", ".txt").FirstOrDefault();
        if (path is null) return;
        LastFolder.Note(path);
        try
        {
            Model.ModelObject model;
            if (FsModelFile.IsFsModel(path))
            {
                var import = FsModelImporter.Import(path, MaterialLibrary.SearchFolders);
                if (import.MissingMaterials.Count > 0)
                    throw new InvalidOperationException(
                        $"its layer files were not found ({string.Join(", ", import.MissingMaterials)}). Open the model in the Analysis window, which asks for them, and use Current model");
                model = import.Model;
            }
            else
            {
                model = AnalysisSession.ModelFromJson(System.IO.File.ReadAllText(path));
            }

            if (model.Element != null) throw new InvalidOperationException("it is a retarder or polarizer model, which fits Mueller matrix data only");
            if (model.Layers.Count == 0) throw new InvalidOperationException("it has no layers");
            model.AnchorRoughnessToLayerBelow();   // as opening a model does
            State.FileModel = model;
            State.FileModelName = System.IO.Path.GetFileNameWithoutExtension(path);
            State.Status = string.Empty;
        }
        catch (Exception ex)
        {
            State.Status = $"The model could not be opened: {ex.Message.TrimEnd('.')}.";
            State.StatusIsError = true;
        }

        RefreshModel();
        RefreshRun();
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e) => await State.AnalyzeAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e) => State.Cancel();

    // ---- Results ----------------------------------------------------------------------------------------------

    private void ParameterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var keys = State.Set.ResultKeys();
        if (_refreshing || ParameterBox.SelectedIndex < 0 || ParameterBox.SelectedIndex >= keys.Count) return;
        State.Parameter = keys[ParameterBox.SelectedIndex];
        RefreshResultsOnly();
    }

    private void XAxisBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var choices = State.Set.XChoices();
        if (_refreshing || XAxisBox.SelectedIndex < 0 || XAxisBox.SelectedIndex >= choices.Count) return;
        State.XAxis = choices[XAxisBox.SelectedIndex].Key;
        RefreshResultsOnly(mapPicture: false);
    }

    private void AverageBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing) return;
        State.PlotAverage = AverageBox.IsChecked == true;
        RefreshResultsOnly(mapPicture: false);
    }

    private void PointMap_SelectionRequested(object? sender, IReadOnlyList<int> selection)
    {
        State.SelectedPoints.Clear();
        foreach (int i in selection) State.SelectedPoints.Add(i);
        RefreshResultsOnly(mapPicture: false);
    }

    private void AllPoints_Click(object sender, RoutedEventArgs e)
    {
        int n = State.Set.ReferenceMap?.Points.Count ?? 0;
        State.SelectedPoints.Clear();
        for (int i = 0; i < n; i++) State.SelectedPoints.Add(i);
        RefreshResultsOnly(mapPicture: false);
    }

    private void NoPoints_Click(object sender, RoutedEventArgs e)
    {
        State.SelectedPoints.Clear();
        RefreshResultsOnly(mapPicture: false);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_table == null) return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(_table.ToText('\t'));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        State.Status = "The table was copied.";
        State.StatusIsError = false;
        RefreshRun();
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_table == null) return;
        string stem = State.Set.IsMaps && State.Parameter != null
            ? "Data Export " + string.Join("_", State.Set.ColumnFor(State.Parameter).Title.Split(System.IO.Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries))
            : "Data Export";
        string? path = Tutorial.NativeOpenFileDialog.PickSaveFile(MainHwnd(), StartFolder(), "Export the table", stem, ("CSV", ".csv"));
        if (path == null) return;
        LastFolder.Note(path);
        try
        {
            // With the byte order mark a spreadsheet reads the units (Å, µm) correctly.
            System.IO.File.WriteAllText(path, _table.ToText(','), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            State.Status = $"Saved {System.IO.Path.GetFileName(path)}.";
            State.StatusIsError = false;
        }
        catch (Exception ex)
        {
            State.Status = $"The table could not be saved: {ex.Message}";
            State.StatusIsError = true;
        }

        RefreshRun();
    }
}
