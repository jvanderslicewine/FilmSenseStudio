// FilmSense SDK example 1: Analysis.
//   • FS Studio's model builder (FilmSense.Sdk.Ui.ModelBuilder) for building and editing the model
//   • open data, model and project files; save the model, the project, the data and an FS-1 model
//   • Fit, with the fit statistics: values ± error bars, iterations, χ², the correlation matrix
//   • the AI fit: the builder's sparkle button (it fits the measurement you give it, finding the structure)
//   • FS Studio's graph with its Smooth plot: the data as dots, the model as a smooth curve between the LEDs
// The window listens to the model (FilmModel.Changed), so the RMSE follows every edit made in the builder.
using System.Diagnostics;
using FilmSense.Sdk;
using FilmSense.Sdk.Ui;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace AnalysisExample;

public sealed class AnalysisPage : UserControl
{
    public ModelBuilder Builder { get; } = new();
    public FilmModel Model { get; private set; }

    private Measurement? _data;
    private FitResult? _lastFit;
    private readonly TextBlock _dataName = new() { Text = "No measurement open.", Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _rmse = new() { FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "–" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _results = new() { Spacing = 10 };
    private readonly SpectrumPlot _plot = new() { Height = 340 };
    private readonly CheckBox _smoothPlot = new() { Content = "Smooth plot (model as smooth curve, data as circles)", IsChecked = true };
    private readonly List<Button> _buttons = new();
    private static readonly FontFamily Mono = new(OperatingSystem.IsWindows() ? "Consolas" : "Menlo");
    private bool _refreshQueued;

    public AnalysisPage()
    {
        // a starting model: silicon, its native oxide, and a Cauchy film to fit
        Model = FilmModel.Create("Si");
        Model.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5, fitThickness: false);
        Model.AddLayer(Material.Cauchy(1.9, 0.01), 100).Name = "SiNx";
        Model.Changed += OnModelChanged;
        Builder.Model = Model;   // the builder edits the model; it also pins the "Powered by Film Sense" badge
        Builder.Error += (_, msg) => Status(msg, error: true);
        Builder.AiFitCancelled += (_, _) => Status("AI fit cancelled; the model is unchanged.");
        Builder.AiFitCompleted += (_, r) =>   // the AI button replaced the model (the same object: the RMSE follows)
        {
            _lastFit = null;
            _results.Children.Clear();
            Status($"AI fit: {r.Structure}, {r.Thickness} on {r.Substrate} · RMSE {r.Rmse:0.000}. " +
                   (r.MetalSubstrateSuspected ? "Check the substrate: it may be a metal." : "Fit for error bars and statistics."));
        };

        string sample = Path.Combine(AppContext.BaseDirectory, "data", "SiNx on Si.fs");
        if (File.Exists(sample)) OpenData(sample);

        _smoothPlot.Click += (_, _) => _plot.Smooth = _smoothPlot.IsChecked == true;
        Content = Layout();
        QueueRefresh();
    }

    // ---- layout --------------------------------------------------------------------------------------------------------

    private FrameworkElement Layout()
    {
        Button B(string text, Func<Task> run, bool accent = false)
        {
            var b = new Button { Content = text, MinWidth = 90 };
            if (accent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out var st) && st is Style style) b.Style = style;
            b.Click += async (_, _) => await run();
            _buttons.Add(b);
            return b;
        }
        StackPanel Row(params UIElement[] items)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var i in items) p.Children.Add(i);
            return p;
        }

        var right = new StackPanel
        {
            Spacing = 12, Padding = new Thickness(20, 16, 20, 40),
            Children =
            {
                new TextBlock { Text = "Files", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                Row(B("Open data…", OpenDataAsync), B("Open model…", OpenModelAsync), B("Open project…", OpenProjectAsync)),
                Row(B("Save model…", SaveModelAsync), B("Save project…", SaveProjectAsync), B("Save data…", SaveDataAsync), B("Save FS-1 model…", SaveFs1Async)),
                _dataName,
                Row(new StackPanel { Children = { new TextBlock { Text = "RMSE", Opacity = 0.7 }, _rmse } }, B("Fit", FitAsync, accent: true), B("AI fit", AiFitAsync)),
                _status,
                _plot,
                _smoothPlot,
                _results,
            },
        };

        var grid = new Grid { Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(440) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new Border
        {
            Padding = new Thickness(12), BorderThickness = new Thickness(0, 0, 1, 0),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], Child = Builder,
        });
        var scroll = new ScrollViewer { Content = right };
        Grid.SetColumn(scroll, 1);
        grid.Children.Add(scroll);
        return grid;
    }

    // ---- files -----------------------------------------------------------------------------------------------------------

    private static async Task<string?> PickOpen(params string[] extensions)
    {
        var picker = new FileOpenPicker();
        foreach (var e in extensions) picker.FileTypeFilter.Add(e);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private static async Task<string?> PickSave(string name, string kind, string extension)
    {
        var picker = new FileSavePicker { SuggestedFileName = name };
        picker.FileTypeChoices.Add(kind, new List<string> { extension });
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private async Task OpenDataAsync()
    {
        if (await PickOpen(".fs", ".txt", ".dat") is { } path) OpenData(path);
    }

    private void OpenData(string path) => Try(() =>
    {
        _data = Measurement.Open(path);
        Builder.Measurement = _data;   // enables the builder's AI button
        _dataName.Text = $"{Path.GetFileName(path)} · {Describe(_data)}";
        _results.Children.Clear();
        Status("");
        QueueRefresh();
    });

    private async Task OpenModelAsync()
    {
        if (await PickOpen(".mod", ".json", ".txt") is not { } path) return;
        Try(() =>
        {
            var model = FilmModel.Load(path);   // FS Studio and FS-1 model files
            SetModel(model);
            Status(model.ImportNotes.Count > 0 ? "Opened an FS-1 model: " + string.Join(" ", model.ImportNotes) : $"Opened {Path.GetFileName(path)}");
        });
    }

    private async Task OpenProjectAsync()
    {
        if (await PickOpen(".proj", ".fsproj") is not { } path) return;
        Try(() =>
        {
            var project = FilmProject.Open(path);
            if (project.Model is { } model) SetModel(model);
            _data = project.Measurement;
            Builder.Measurement = _data;
            _dataName.Text = _data == null ? "The project has no ellipsometry data." : $"{project.Active!.Name} · {Describe(_data)}";
            _results.Children.Clear();
            if (project.LastFit is { } fit) _results.Children.Add(ParameterTable(fit));
            Status($"Opened project {Path.GetFileName(path)} ({project.Samples.Count} sample{(project.Samples.Count == 1 ? "" : "s")})");
            QueueRefresh();
        });
    }

    private async Task SaveModelAsync()
    {
        if (await PickSave("model", "FS Studio model", ".mod") is { } path) Try(() => { Model.Save(path); Status($"Saved {path}"); });
    }

    private async Task SaveProjectAsync()
    {
        if (await PickSave("project", "FS Studio project", ".proj") is { } path)
            Try(() =>
            {
                var project = FilmProject.Create(_data, Model);
                project.LastFit = _lastFit;
                project.Save(path);
                Status($"Saved {path}");
            });
    }

    private async Task SaveDataAsync()
    {
        if (_data == null) { Status("Open a measurement first.", error: true); return; }
        if (await PickSave("data", "Film Sense data", ".fs") is { } path) Try(() => { _data.Save(path); Status($"Saved {path}"); });
    }

    private async Task SaveFs1Async()
    {
        if (await PickSave("model", "FS-1 model", ".txt") is { } path)
            Try(() =>
            {
                var notes = Model.SaveFs1(path);   // the layer files it needs go next to it
                Status($"Saved {path}" + (notes.Count > 0 ? " · " + string.Join(" ", notes) : ""));
            });
    }

    // ---- fitting ---------------------------------------------------------------------------------------------------------

    /// <summary>Fits in the background; then shows the values, the statistics and the correlation matrix.</summary>
    public async Task FitAsync()
    {
        if (_data is not { } data) { Status("Open a measurement first.", error: true); return; }
        await Busy("Fitting…", async () =>
        {
            var model = Model;
            var r = await Task.Run(() => Fitting.Fit(model, data));
            _lastFit = r;
            _results.Children.Clear();
            _results.Children.Add(ParameterTable(r));
            _results.Children.Add(new TextBlock
            {
                Text = $"{r.Iterations} iterations · {r.StopReason} · {r.Points} points, {r.DegreesOfFreedom} degrees of freedom · " +
                       $"reduced χ² {r.ReducedChiSquare:0.0} · {r.Duration.TotalSeconds:0.00} s",
                Opacity = 0.75, TextWrapping = TextWrapping.Wrap,
            });
            if (r.Correlation is { } rho) _results.Children.Add(CorrelationGrid(r, rho));
            foreach (var (a, b, c) in r.StronglyCorrelated(0.9))
                _results.Children.Add(new TextBlock { Text = $"{a} and {b} are strongly correlated (ρ = {c:0.00}): the data hardly tells them apart.", Foreground = new SolidColorBrush(Colors.Orange), TextWrapping = TextWrapping.Wrap });
            Status($"Fit: RMSE {r.RmseBefore:0.000} → {r.Rmse:0.000}");
        });
    }

    /// <summary>The AI fit, as the builder's sparkle button runs it: it detects the substrate, finds the layer
    /// structure and fits it; the model in the builder is replaced (AiFitCompleted reports it).</summary>
    public async Task AiFitAsync()
    {
        if (_data == null) { Status("Open a measurement first.", error: true); return; }
        Status("AI fit running (a few seconds)…");
        await Builder.RunAiAsync();
    }

    private static FrameworkElement ParameterTable(FitResult r)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = $"{"Parameter",-20} {"start",10} {"fitted",12}  ± error (90 %)", FontFamily = Mono, FontSize = 12, Opacity = 0.6 });
        foreach (var p in r.Parameters)
            panel.Children.Add(new TextBlock
            {
                Text = $"{p.Key,-20} {p.StartValue,10:G5} {p.Value,12:G6}" + (double.IsNaN(p.Error) ? "" : $"  ± {p.Error:G3}") + (p.AtLimit ? "  at its limit" : ""),
                FontFamily = Mono, FontSize = 12,
            });
        return panel;
    }

    /// <summary>The correlation matrix as a grid, coloured by |ρ| (the covariance matrix is FitResult.Covariance).</summary>
    private static FrameworkElement CorrelationGrid(FitResult r, double[,] rho)
    {
        int m = r.Parameters.Count;
        var grid = new Grid { ColumnSpacing = 2, RowSpacing = 2 };
        for (int i = 0; i <= m; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        void Cell(int row, int col, UIElement e) { Grid.SetRow((FrameworkElement)e, row); Grid.SetColumn((FrameworkElement)e, col); grid.Children.Add(e); }
        for (int i = 0; i < m; i++)
        {
            string name = r.Parameters[i].Key.Split('.')[0] + (r.Parameters[i].Layer is { } l ? $" {l}" : "");
            Cell(0, i + 1, new TextBlock { Text = name, FontSize = 11, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center });
            Cell(i + 1, 0, new TextBlock { Text = name, FontSize = 11, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            for (int j = 0; j < m; j++)
            {
                double a = Math.Min(1, Math.Abs(rho[i, j]));
                byte alpha = (byte)(40 + 180 * a * a);
                Cell(i + 1, j + 1, new Border
                {
                    Width = 64, Height = 26, CornerRadius = new CornerRadius(3),
                    Background = new SolidColorBrush(rho[i, j] >= 0 ? Windows.UI.Color.FromArgb(alpha, 0xD9, 0x45, 0x3F) : Windows.UI.Color.FromArgb(alpha, 0x4F, 0x8D, 0xF7)),
                    Child = new TextBlock { Text = rho[i, j].ToString("0.00"), FontFamily = Mono, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                });
            }
        }
        return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "Correlation", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, grid } };
    }

    // ---- the RMSE follows the model --------------------------------------------------------------------------------------

    private void SetModel(FilmModel model)
    {
        Model.Changed -= OnModelChanged;
        Model = model;
        Model.Changed += OnModelChanged;
        Builder.Model = model;
        _lastFit = null;
        QueueRefresh();
    }

    private void OnModelChanged(object? sender, EventArgs e) => QueueRefresh();

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _refreshQueued = false;
            Try(() => _rmse.Text = _data == null ? "–" : Fitting.Rmse(Model, _data).ToString("0.000"));
            _plot.Title = _data?.FilePath is { } file ? Path.GetFileName(file) : "";
            _plot.Show(_data, Model);   // the graph follows the model, as the RMSE does
        });
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------

    private static string Describe(Measurement m) =>
        $"{m.Wavelengths.Count} wavelengths · {string.Join(", ", m.AnglesOfIncidence.Select(a => $"{a:0.#}°"))}";

    private async Task Busy(string text, Func<Task> work)
    {
        foreach (var b in _buttons) b.IsEnabled = false;
        Status(text);
        try { await work(); }
        catch (Exception ex) { Status(ex.Message, error: true); }
        finally { foreach (var b in _buttons) b.IsEnabled = true; }
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { Status(ex.Message, error: true); }
    }

    private void Status(string text, bool error = false)
    {
        _status.Text = text;
        _status.Foreground = error ? new SolidColorBrush(Colors.IndianRed) : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    }
}
