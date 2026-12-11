using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace FilmSense.Sdk.Ui;

/// <summary>
/// FS Studio's model builder (the Analysis panel's layer stack) for a <see cref="FilmModel"/>: add layers from the
/// material library or as dispersion models, open a layer to see and edit its parameters, fit them, grade, rename, move
/// and remove layers, surface roughness and the model options. Edits go straight into the model; the builder redraws
/// whenever the model changes, also when your code changes it (it listens to <see cref="FilmModel.Changed"/>).
/// <para>Interaction as in FS Studio: click a layer to open its parameters; click a value to edit it (value, fit range,
/// fit); right-click a value to fit it or not (fitted values carry the red star); Shift+wheel over a value nudges it
/// (Ctrl finer, Alt coarser); right-click a layer for its menu; double-click a layer's name to rename it.</para>
/// <para>The builder pins the "Powered by Film Sense" badge (required in any program using the SDK) to the window's
/// bottom-right corner, where it stays visible at any window size.</para>
/// <code>
/// var builder = new ModelBuilder { Model = FilmModel.Create("Si") };
/// window.Content = builder;
/// </code>
/// </summary>
public sealed class ModelBuilder : UserControl
{
    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model), typeof(FilmModel), typeof(ModelBuilder), new PropertyMetadata(null, (d, e) => ((ModelBuilder)d).Attach((FilmModel?)e.OldValue, (FilmModel?)e.NewValue)));

    /// <summary>The model shown and edited.</summary>
    public FilmModel? Model
    {
        get => (FilmModel?)GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    /// <summary>Raised after the user changed the model in the builder (the model's own <see cref="FilmModel.Changed"/>
    /// is raised as well, also for changes made by code).</summary>
    public event EventHandler? Edited;

    /// <summary>Raised when an edit could not be made (the message says why).</summary>
    public event EventHandler<string>? Error;

    /// <summary>The layer that is open (its parameters shown under it), or null.</summary>
    public ModelLayer? SelectedLayer { get; private set; }

    /// <summary>Thickness given to a layer added from the builder, in nm.</summary>
    public double NewLayerThickness { get; set; } = 100;

    private readonly StackPanel _stack = new() { Spacing = 0 };
    private readonly StackPanel _options = new() { Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _empty = new() { Text = "No model yet.", Margin = new Thickness(8), Opacity = 0.7 };
    private bool _redrawQueued;
    private bool _angleOffsetShown;
    private bool _wavelengthShiftShown;
    private readonly PoweredByFilmSense _badge;

    public ModelBuilder()
    {
        var toolbar = BuildToolbar();
        var scroll = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 12, 0), Children = { _stack, _options } },
        };
        var root = new Grid { RowSpacing = 6 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(toolbar);
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;

        // "Powered by Film Sense", pinned to the window's bottom-right corner (created now, so SDK calls made while the
        // window is being built already find it)
        _badge = new PoweredByFilmSense();
        Loaded += (_, _) => { if (XamlRoot != null) PoweredByFilmSense.PinTo(XamlRoot, _badge); };

        ActualThemeChanged += (_, _) => Redraw();
        Redraw();
    }

    // ---- model --------------------------------------------------------------------------------------------------------

    private void Attach(FilmModel? old, FilmModel? model)
    {
        if (old != null) old.Changed -= OnModelChanged;
        if (model != null) model.Changed += OnModelChanged;
        SelectedLayer = null;
        Redraw();
    }

    private void OnModelChanged(object? sender, EventArgs e)
    {
        // Several changes in a row (a fit, a script) redraw once; changes from another thread are marshalled here.
        if (_redrawQueued) return;
        _redrawQueued = true;
        DispatcherQueue.TryEnqueue(() => { _redrawQueued = false; Redraw(); });
    }

    /// <summary>Runs a user edit: errors are reported (not thrown), and <see cref="Edited"/> follows a change.</summary>
    private void Edit(Action change)
    {
        try
        {
            change();
            Edited?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, ex.Message);
        }
    }

    // ---- toolbar ------------------------------------------------------------------------------------------------------

    private FrameworkElement BuildToolbar()
    {
        var add = IconButton("", "Add a layer above the open one (on top when none is open)");
        add.Flyout = BuildAddFlyout();
        var remove = IconButton("", "Remove the open layer");
        remove.Click += (_, _) => { if (SelectedLayer is { IsSubstrate: false } l) Edit(() => Model!.RemoveLayer(l.Number)); };
        var replace = IconButton("", "Replace the open layer's material");
        replace.Flyout = BuildAddFlyout(replace: true);
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2,
            Children = { add, remove, replace, new AppBarSeparator { Width = 1 }, BuildAiButton() },
        };
    }

    // ---- the AI fit (FS Studio's sparkle button) ----------------------------------------------------------------------

    /// <summary>The measurement the AI button fits (set it to enable the button).</summary>
    public Measurement? Measurement
    {
        get => _measurement;
        set
        {
            _measurement = value;
            _aiButton.IsEnabled = value != null && !_aiRunning;
        }
    }

    /// <summary>Raised when the AI button's fit has replaced the model (the model's own Changed is raised too).</summary>
    public event EventHandler<AiFitResult>? AiFitCompleted;

    /// <summary>Raised when the user cancels the AI fit's substrate question: the model is unchanged.</summary>
    public event EventHandler? AiFitCancelled;

    /// <summary>The last AI fit's result: the fitted model, its RMSE, substrate, structure and thickness.</summary>
    public AiFitResult? LastAiFit { get; private set; }

    private Measurement? _measurement;
    private bool _aiRunning;
    private readonly Button _aiButton = new() { Padding = new Thickness(8, 6, 8, 6), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), IsEnabled = false };
    private readonly ProgressRing _aiRing = new() { Width = 15, Height = 15, IsActive = true };

    private Button BuildAiButton()
    {
        _aiButton.Content = Sparkle();
        ToolTipService.SetToolTip(_aiButton,
            "AI fit: finds the substrate and the model, fitted to the measurement. Right-click: choose the substrate.");
        _aiButton.Click += async (_, _) => await RunAiAsync(AiFitting.AutoSubstrate);
        _aiButton.ContextRequested += (s, e) =>
        {
            e.Handled = true;
            var menu = new MenuFlyout();
            foreach (var sub in AiFitting.AvailableSubstrates)
            {
                var item = new MenuFlyoutItem { Text = $"AI fit on {SubstrateName(sub)}", IsEnabled = Measurement != null && !_aiRunning };
                item.Click += async (_, _) => await RunAiAsync(sub);
                menu.Items.Add(item);
            }
            menu.ShowAt((FrameworkElement)s);
        };
        return _aiButton;
    }

    /// <summary>Runs the AI fit on <see cref="Measurement"/> and puts its model in place of the current one.</summary>
    public async Task RunAiAsync(string substrate = AiFitting.AutoSubstrate)
    {
        if (Model is not { } model) return;
        if (Measurement is not { } data) { Error?.Invoke(this, "Open a measurement first: the AI fit needs the data."); return; }
        _aiRunning = true;
        _aiButton.IsEnabled = false;
        _aiButton.Content = _aiRing;
        try
        {
            var r = await Task.Run(() => AiFitting.Run(data, substrate));
            bool metal = r.MetalSubstrateSuspected;   // checked by the automatic detection only: kept over a rerun
            if (r.OtherPossibleSubstrate is { } other)
            {
                // the data can't tell the substrates apart (a thin absorbing film fits either): the user knows. One short
                // question, no fit numbers; the other substrate is fitted only when chosen.
                var dialog = new ContentDialog
                {
                    Title = "Choose the substrate",
                    Content = new TextBlock { Text = "The AI can't determine the substrate. Please choose one below.", TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = SubstrateName(r.Substrate), SecondaryButtonText = SubstrateName(other), CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot,
                };
                var answer = await dialog.ShowAsync();
                if (answer == ContentDialogResult.None) { AiFitCancelled?.Invoke(this, EventArgs.Empty); return; }
                if (answer == ContentDialogResult.Secondary)
                    r = (await Task.Run(() => AiFitting.Run(data, other))) with { MetalSubstrateSuspected = metal };
            }
            model.ReplaceWith(r.Model);
            SelectedLayer = null;
            LastAiFit = r;
            AiFitCompleted?.Invoke(this, r);
            Edited?.Invoke(this, EventArgs.Empty);
            if (metal)
                await new ContentDialog
                {
                    Title = "Check the substrate",
                    Content = new TextBlock { Text = "The data looks like a film on a metal substrate. Set the substrate, then fit.", TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "OK", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot,
                }.ShowAsync();
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, "AI fit: " + ex.Message);
        }
        finally
        {
            _aiRunning = false;
            _aiButton.Content = Sparkle();
            _aiButton.IsEnabled = Measurement != null;
        }
    }

    private static string SubstrateName(string s) => s switch { "si" => "Si", "glass" => "Glass", "sio2" => "fused silica", _ => s };

    /// <summary>FS Studio's AI sparkle (a big and a small four-pointed star).</summary>
    private static FrameworkElement Sparkle()
    {
        var geo = new PathGeometry();
        void Star(double cx, double top, double bottom, double left, double right, double k)
        {
            double cy = (top + bottom) / 2;
            var f = new PathFigure { StartPoint = new(cx, top), IsClosed = true, IsFilled = true };
            void C(double x1, double y1, double x2, double y2, double x, double y) =>
                f.Segments.Add(new BezierSegment { Point1 = new(x1, y1), Point2 = new(x2, y2), Point3 = new(x, y) });
            double h = right - cx, v = bottom - cy;
            C(cx + 0.07 * k * h, cy - 0.42 * v, cx + 0.42 * h, cy - 0.07 * v, right, cy);
            C(cx + 0.42 * h, cy + 0.07 * v, cx + 0.07 * k * h, cy + 0.42 * v, cx, bottom);
            C(cx - 0.07 * k * h, cy + 0.42 * v, cx - 0.42 * h, cy + 0.07 * v, left, cy);
            C(cx - 0.42 * h, cy - 0.07 * v, cx - 0.07 * k * h, cy - 0.42 * v, cx, top);
            geo.Figures.Add(f);
        }
        Star(9.5, 5, 24, 0, 19, 1);     // M9.5 5 … 19 14.5 … 9.5 24 … 0 14.5
        Star(18.5, 0, 10, 14, 23, 1);   // M18.5 0 … 23 5 … 18.5 10 … 14 5
        var path = new Microsoft.UI.Xaml.Shapes.Path { Data = geo, Fill = Look.TextPrimary, Stretch = Stretch.Uniform };
        return new Viewbox { Width = 15, Height = 15, Child = path };
    }

    private static Button IconButton(string glyph, string tip)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 15 },
            Padding = new Thickness(8, 6, 8, 6),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(b, tip);
        return b;
    }

    /// <summary>Search-first, as FS Studio: type a material name (Si, Al, SiO2 …) or pick a dispersion model.</summary>
    private Flyout BuildAddFlyout(bool replace = false)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
        var search = new TextBox { PlaceholderText = "Search materials (Si, Al, SiO2 …)" };
        var results = new StackPanel { Spacing = 1 };
        var kinds = new StackPanel { Spacing = 1 };

        void Pick(Func<Material> make)
        {
            flyout.Hide();
            Edit(() =>
            {
                var model = Model ?? throw new InvalidOperationException("There is no model.");
                var material = make();
                if (replace)
                {
                    var target = SelectedLayer ?? throw new InvalidOperationException("Open a layer first (click it).");
                    target.SetMaterial(material);
                    return;
                }
                ModelLayer added;
                if (SelectedLayer is { IsSubstrate: false, IsRoughness: false, IsBackside: false } sel)
                    added = model.InsertLayer(sel.Number + 1, material, NewLayerThickness);
                else
                    added = model.AddLayer(material, NewLayerThickness);
                SelectedLayer = added;
            });
        }

        Button Item(string text, string? sub, Func<Material> make)
        {
            var content = new StackPanel { Children = { new TextBlock { Text = text } } };
            if (sub != null) content.Children.Add(new TextBlock { Text = sub, FontSize = 11, Foreground = Look.TextTertiary });
            var b = new Button
            {
                Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(8, 4, 8, 4),
            };
            b.Click += (_, _) => Pick(make);
            return b;
        }

        search.TextChanged += (_, _) =>
        {
            results.Children.Clear();
            string q = search.Text.Trim();
            if (q.Length == 0) return;
            foreach (var m in Material.Search(q, 12))
            {
                var path = m.FilePath;
                results.Children.Add(Item(m.Name, m.Category, () => Material.FromFile(path)));
            }
            if (results.Children.Count == 0) results.Children.Add(new TextBlock { Text = "No match", Margin = new Thickness(8, 4, 8, 4), Foreground = Look.TextTertiary });
        };
        search.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && results.Children.OfType<Button>().FirstOrDefault() is { } first)
            {
                e.Handled = true;
                var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(first);
                peer.Invoke();
            }
        };

        kinds.Children.Add(new TextBlock { Text = "Dispersion models", FontSize = 11, Foreground = Look.TextTertiary, Margin = new Thickness(8, 6, 0, 2) });
        kinds.Children.Add(Item("Cauchy", "transparent film: n = A + B/λ² + C/λ⁴", () => Material.Cauchy()));
        kinds.Children.Add(Item("Cauchy FS", "Cauchy at 633 nm (n633, nSlope)", () => Material.CauchyFs()));
        kinds.Children.Add(Item("Tauc-Lorentz", "amorphous films with a band gap", () => Material.Oscillators(1.0, Oscillator.TaucLorentz(100, 3.5, 1, 1.1))));
        kinds.Children.Add(Item("Drude-Lorentz", "metals and transparent conductors", () => Material.Oscillators(1.0, Oscillator.Drude(9, 0.1), Oscillator.Lorentz(5, 3, 1))));
        kinds.Children.Add(Item("Oscillators", "ε∞ only; add oscillators in the layer", () => Material.Oscillators(1.0)));
        kinds.Children.Add(Item("Void", "n = 1 (air gap)", () => Material.Void));

        flyout.Content = new StackPanel
        {
            Width = 280, Spacing = 6,
            Children = { search, new ScrollViewer { MaxHeight = 260, Content = results }, kinds },
        };
        flyout.Opened += (_, _) => { search.Text = ""; results.Children.Clear(); search.Focus(FocusState.Programmatic); };
        return flyout;
    }

    // ---- drawing ------------------------------------------------------------------------------------------------------

    /// <summary>Rebuilds the stack from the model (models are small: a full redraw is instant and always right).</summary>
    public void Redraw()
    {
        _stack.Children.Clear();
        _options.Children.Clear();
        var model = Model;
        if (model == null)
        {
            _stack.Children.Add(_empty);
            return;
        }
        if (SelectedLayer != null && !model.Layers.Contains(SelectedLayer) && !model.BacksideLayers.Contains(SelectedLayer)) SelectedLayer = null;

        // the roughness slot (the ambient side), then the films top first, the substrate, the backside films
        _stack.Children.Add(RoughnessSlot(model));
        var front = model.Layers.Where(l => !l.IsRoughness).Reverse().ToList();
        int shade = 0;
        foreach (var layer in front.Concat(model.BacksideLayers))
            _stack.Children.Add(LayerRow(layer, shade++));
        _options.Children.Add(OptionsSection(model));
    }

    private FrameworkElement RoughnessSlot(FilmModel model)
    {
        var rough = model.Roughness;
        bool on = rough != null, selected = on && rough!.Equals(SelectedLayer);

        var toggle = new ToggleSwitch { IsOn = on, MinWidth = 0, Margin = new Thickness(0, 0, -12, 0), OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(toggle, "Surface roughness: a 50/50 EMA of the top layer and void, its thickness fit");
        toggle.Toggled += (_, _) =>
        {
            if (toggle.IsOn == (Model?.Roughness != null)) return;
            Edit(() => { if (toggle.IsOn) Model!.AddRoughness(2); else Model!.RemoveRoughness(); });
        };

        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (on)
        {
            label.Children.Add(new TextBlock { Text = "Roughness", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            label.Children.Add(new TextBlock { Text = "EMA 50:50 with void", FontSize = 11, Foreground = Look.TextSecondary });
        }
        else label.Children.Add(new TextBlock { Text = "Roughness", FontSize = 12, Foreground = Look.TextTertiary });

        var grid = new Grid { Padding = new Thickness(6, 3, 6, 3), ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(toggle, 1); grid.Children.Add(toggle);
        Grid.SetColumn(label, 2); grid.Children.Add(label);
        if (on)
        {
            var th = ThicknessCell(rough!);
            Grid.SetColumn(th, 3);
            grid.Children.Add(th);
            var strip = new Rectangle { Width = 6, RadiusX = 2, RadiusY = 2, Fill = Look.Strip(rough!.Color, null), Margin = new Thickness(0, 3, 0, 3) };
            grid.Children.Add(strip);
        }

        var slot = new Grid { Height = 38, Background = new SolidColorBrush(Colors.Transparent) };
        slot.Children.Add(new Border { Background = Look.Slot(this, on, selected), CornerRadius = new CornerRadius(4) });
        slot.Children.Add(grid);
        slot.Tapped += (_, e) => { if (on) { Toggle(rough!); e.Handled = true; } };

        var panel = new StackPanel { Children = { slot } };
        if (selected) panel.Children.Add(Editor(rough!));
        return panel;
    }

    private FrameworkElement LayerRow(ModelLayer layer, int shadeIndex)
    {
        bool selected = layer.Equals(SelectedLayer);
        var name = new TextBlock { Text = layer.Name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        string sub = layer.IsSubstrate ? $"Substrate: {Kind(layer)}" : layer.IsBackside ? $"Layer {layer.Number}: {Kind(layer)}" : $"Layer {layer.Number}: {Kind(layer)}";
        var label = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { name, new TextBlock { Text = sub, FontSize = 11, Foreground = Look.TextSecondary, TextTrimming = TextTrimming.CharacterEllipsis } },
        };
        name.DoubleTapped += (_, e) => { e.Handled = true; Rename(layer, name); };

        var header = new Grid { Height = 32, Background = new SolidColorBrush(Colors.Transparent), ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(label);
        if (!layer.IsSubstrate)
        {
            var th = ThicknessCell(layer);
            Grid.SetColumn(th, 1);
            header.Children.Add(th);
        }
        ToolTipService.SetToolTip(header, "Click to open its parameters · double-click the name to rename · right-click for layer options");
        header.Tapped += (_, e) => { e.Handled = true; Toggle(layer); };
        header.ContextRequested += (s, e) => { e.Handled = true; LayerMenu(layer).ShowAt((FrameworkElement)s); };

        var content = new StackPanel { Children = { header } };
        if (selected) content.Children.Add(Editor(layer));

        var row = new Grid
        {
            Margin = new Thickness(0, 1, 0, 1), Padding = new Thickness(6, 3, 6, 3), CornerRadius = new CornerRadius(4), ColumnSpacing = 8,
            Background = Look.Shade(this, shadeIndex, selected),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new Rectangle { Width = 6, RadiusX = 2, RadiusY = 2, Fill = Look.Strip(layer.Color, layer.GradeShades) });
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        return row;
    }

    private static string Kind(ModelLayer l) => l.MaterialKind.Length > 0 ? l.MaterialKind : "Material";

    /// <summary>Opens a layer (shows its parameters under it), or closes the open one (null).</summary>
    public void Select(ModelLayer? layer)
    {
        SelectedLayer = layer;
        Redraw();
    }

    private void Toggle(ModelLayer layer)
    {
        SelectedLayer = layer.Equals(SelectedLayer) ? null : layer;
        Redraw();
    }

    /// <summary>A layer's thickness on its row, as a parameter: star, value; click to edit, right-click to fit,
    /// Shift+wheel to nudge.</summary>
    private FrameworkElement ThicknessCell(ModelLayer layer)
    {
        var p = layer.Parameters.FirstOrDefault(x => x.Name == "Thickness");
        var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Colors.Transparent) };
        cell.Children.Add(Look.Star(this, layer.FitThickness));
        cell.Children.Add(new TextBlock
        {
            Text = Look.FormatThickness(layer.Thickness), FontFamily = Look.Mono, FontSize = 12,
            FontWeight = Look.Weight(layer.FitThickness), Foreground = Look.Value(layer.FitThickness), VerticalAlignment = VerticalAlignment.Center,
        });
        if (p != null) MakeParameterInteractive(cell, p, "Thickness", "nm");
        return cell;
    }

    // ---- the open layer's parameters ------------------------------------------------------------------------------------

    private FrameworkElement Editor(ModelLayer layer)
    {
        var panel = new StackPanel { Spacing = 6 };
        var groups = layer.Groups;
        foreach (var g in groups) panel.Children.Add(Group(layer, g));
        if (groups.Count == 0)
            panel.Children.Add(new TextBlock { Text = layer.IsRoughness ? "Mixes the layer below with void, 50:50." : "No parameters.", FontSize = 12, Foreground = Look.TextTertiary });
        return new Border
        {
            Margin = new Thickness(0, 4, 0, 2), Padding = new Thickness(8), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Background = Look.CardBackground, BorderBrush = Look.CardStroke, Child = panel,
        };
    }

    private FrameworkElement Group(ModelLayer layer, ParameterGroup g)
    {
        var body = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        switch (g.Kind)
        {
            case ParameterGroupKind.Oscillator:
                head.Children.Add(new TextBlock
                {
                    Text = g.Title, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 1), Opacity = g.Enabled ? 1 : 0.45,
                    Foreground = new SolidColorBrush(Look.ParseHex(g.AccentColor, Colors.SteelBlue)),
                });
                int index = g.OscillatorIndex ?? 0;
                var eye = SmallButton(g.Enabled ? "" : "", g.Enabled ? "Switch this oscillator off" : "Switch this oscillator on");
                eye.Margin = new Thickness(6, 0, 0, 0);
                eye.Click += (_, _) => Edit(() => layer.SetOscillatorEnabled(index, !g.Enabled));
                var del = SmallButton("", "Delete this oscillator");
                del.Click += (_, _) => Edit(() => layer.RemoveOscillator(index));
                head.Children.Add(eye);
                head.Children.Add(del);
                break;
            case ParameterGroupKind.OscillatorHeader:
                head.Children.Add(Header(g.Title));
                var addOsc = new Button { Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(6, 1, 6, 1), VerticalAlignment = VerticalAlignment.Center };
                addOsc.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { new FontIcon { Glyph = "", FontSize = 10 }, new TextBlock { Text = "Add", FontSize = 11 } } };
                ToolTipService.SetToolTip(addOsc, "Add an oscillator");
                var menu = new MenuFlyout();
                void AddKind(string text, Func<Oscillator> make)
                {
                    var item = new MenuFlyoutItem { Text = text };
                    item.Click += (_, _) => Edit(() => layer.AddOscillator(make()));
                    menu.Items.Add(item);
                }
                AddKind("Tauc-Lorentz", () => Oscillator.TaucLorentz(50, 4, 1.5, 2));
                AddKind("Gaussian", () => Oscillator.Gaussian(1, 4, 0.5));
                AddKind("Lorentz", () => Oscillator.Lorentz(1, 4, 0.5));
                AddKind("Drude", () => Oscillator.Drude(9, 0.1));
                addOsc.Flyout = menu;
                var fitAll = SmallButton("", "Fit all: mark every oscillator's parameters for fitting; when all are already fit, turn them all off");
                fitAll.Width = fitAll.Height = 24;
                fitAll.Click += (_, _) => Edit(() =>
                {
                    var oscParams = layer.Groups.Where(x => x.Kind == ParameterGroupKind.Oscillator && x.Enabled).SelectMany(x => x.Parameters).Select(x => x.Parameter).ToList();
                    bool all = oscParams.Count > 0 && oscParams.All(x => x.Fit);
                    foreach (var x in oscParams) Model!.SetParameter(x.Key, x.Value, !all);
                });
                head.Children.Add(addOsc);
                head.Children.Add(fitAll);
                break;
            case ParameterGroupKind.Tabulated:
                head.Children.Add(new TextBlock { Text = "Tabulated n,k (fixed)", FontSize = 12, Foreground = Look.TextTertiary });
                break;
            default:
                if (!string.IsNullOrEmpty(g.Title) && (g.Kind != ParameterGroupKind.Material || layer.Groups.Count > 1)) head.Children.Add(Header(g.Title));
                break;
        }
        if (head.Children.Count > 0) body.Children.Add(head);

        int columns = Math.Clamp(g.Lines.Count == 0 ? 1 : g.Lines.Max(l => l.Count), 1, 5);
        foreach (var line in g.Lines)
        {
            var grid = new Grid { ColumnSpacing = 4, Opacity = g.Enabled ? 1 : 0.45 };
            for (int c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < line.Count; i++)
            {
                int row = i / columns;
                while (grid.RowDefinitions.Count <= row) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var cell = ParameterCell(line[i]);
                Grid.SetColumn(cell, i % columns);
                Grid.SetRow(cell, row);
                grid.Children.Add(cell);
            }
            body.Children.Add(grid);
        }

        var outer = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (g.Kind == ParameterGroupKind.Oscillator)
            outer.Children.Add(new Border { Width = 3, Margin = new Thickness(0, 2, 6, 2), CornerRadius = new CornerRadius(1.5), Background = new SolidColorBrush(Look.ParseHex(g.AccentColor, Colors.SteelBlue)) });
        Grid.SetColumn(body, 1);
        outer.Children.Add(body);
        return outer;
    }

    private static TextBlock Header(string title) => new()
    {
        Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Look.TextSecondary,
        Margin = new Thickness(0, 2, 0, 2), VerticalAlignment = VerticalAlignment.Center,
    };

    private static Button SmallButton(string glyph, string tip)
    {
        var b = new Button
        {
            Width = 22, Height = 22, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
        };
        ToolTipService.SetToolTip(b, tip);
        return b;
    }

    /// <summary>A parameter: star, name, value. Lights up under the pointer; click edits, right-click fits, Shift+wheel
    /// nudges.</summary>
    private FrameworkElement ParameterCell(LabeledParameter lp)
    {
        var p = lp.Parameter;
        var cell = new Border { Padding = new Thickness(4, 3, 4, 3), CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Colors.Transparent) };
        cell.Child = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children =
            {
                Look.Star(this, p.Fit),
                new TextBlock { Text = lp.Label, FontSize = 13, Foreground = Look.TextSecondary, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = Look.FormatValue(p.Value), FontFamily = Look.Mono, FontSize = 13, FontWeight = Look.Weight(p.Fit), Foreground = Look.Value(p.Fit), VerticalAlignment = VerticalAlignment.Center },
            },
        };
        cell.PointerEntered += (_, _) => cell.Background = Look.SubtleHover;
        cell.PointerExited += (_, _) => cell.Background = new SolidColorBrush(Colors.Transparent);
        MakeParameterInteractive(cell, p, lp.Label, p.Unit);
        return cell;
    }

    private void MakeParameterInteractive(FrameworkElement target, ModelParameter p, string label, string unit)
    {
        string tip = $"{label} = {p.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}{(string.IsNullOrEmpty(unit) ? "" : " " + unit)}"
                     + "\nClick: value and fit range · right-click: fit on / off · Shift+wheel: nudge";
        ToolTipService.SetToolTip(target, tip);
        if (string.IsNullOrEmpty(p.Key)) return;
        target.Tapped += (_, e) => { e.Handled = true; EditFlyout(target, p, label, unit); };
        target.ContextRequested += (_, e) => { e.Handled = true; Edit(() => Model!.SetParameter(p.Key, p.Value, !p.Fit)); };
        target.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((s, e) =>
        {
            var mods = e.KeyModifiers;
            if ((mods & VirtualKeyModifiers.Shift) == 0) return;
            int delta = e.GetCurrentPoint((UIElement)s).Properties.MouseWheelDelta;
            if (delta == 0) return;
            double step = p.Name == "Thickness" ? 1 : NudgeStep(p.Value);
            if ((mods & VirtualKeyModifiers.Control) != 0) step /= 10;
            if ((mods & VirtualKeyModifiers.Menu) != 0) step *= 10;
            double v = Math.Clamp(p.Value + Math.Sign(delta) * step, p.Min, p.Max);
            e.Handled = true;
            Edit(() => Model!.SetParameter(p.Key, v));
        }), true);
    }

    /// <summary>About 1 % of the value's order of magnitude.</summary>
    private static double NudgeStep(double v)
    {
        double a = Math.Abs(v);
        return a < 1e-12 ? 0.001 : Math.Pow(10, Math.Floor(Math.Log10(a)) - 2);
    }

    /// <summary>The parameter's settings: value, fit, fit range.</summary>
    private void EditFlyout(FrameworkElement target, ModelParameter p, string label, string unit)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        TextBox Box(double v) => new() { Text = v.ToString("R", inv), MinWidth = 90 };
        var value = Box(p.Value);
        var min = Box(p.Min);
        var max = Box(p.Max);
        var fit = new CheckBox { Content = "Fit", IsChecked = p.Fit, MinWidth = 0 };
        var ok = new Button { Content = "OK", HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 70 };
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(int r, string text, FrameworkElement e)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.TextSecondary };
            Grid.SetRow(t, r); grid.Children.Add(t);
            Grid.SetRow(e, r); Grid.SetColumn(e, 1); grid.Children.Add(e);
        }
        Row(0, string.IsNullOrEmpty(unit) ? label : $"{label} ({unit})", value);
        Row(1, "Fit range from", min);
        Row(2, "to", max);
        var flyout = new Flyout
        {
            Content = new StackPanel { Width = 250, Spacing = 8, Children = { grid, fit, ok } },
        };
        void Commit()
        {
            flyout.Hide();
            Edit(() =>
            {
                double Parse(TextBox b, double fallback) => double.TryParse(b.Text, System.Globalization.NumberStyles.Float, inv, out var d) ? d : fallback;
                double lo = Parse(min, p.Min), hi = Parse(max, p.Max);
                if (lo != p.Min || hi != p.Max) Model!.SetParameterRange(p.Key, lo, hi);
                Model!.SetParameter(p.Key, Parse(value, p.Value), fit.IsChecked == true);
            });
        }
        ok.Click += (_, _) => Commit();
        foreach (var box in new[] { value, min, max })
            box.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; Commit(); } };
        flyout.Opened += (_, _) => { value.Focus(FocusState.Programmatic); value.SelectAll(); };
        flyout.ShowAt(target);
    }

    // ---- layer menu, rename ---------------------------------------------------------------------------------------------

    private MenuFlyout LayerMenu(ModelLayer layer)
    {
        var menu = new MenuFlyout();
        void Item(string text, string glyph, Action act, bool enabled = true)
        {
            var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            i.Click += (_, _) => Edit(act);
            menu.Items.Add(i);
        }
        var model = Model!;
        bool film = !layer.IsSubstrate && !layer.IsRoughness && !layer.IsBackside;
        int films = model.Layers.Count(l => !l.IsSubstrate && !l.IsRoughness);
        var rename = new MenuFlyoutItem { Text = "Rename layer", Icon = new FontIcon { Glyph = "" } };
        rename.Click += (_, _) => Rename(layer, null);
        menu.Items.Add(rename);
        Item(layer.FitThickness ? "Don't fit thickness" : "Fit thickness", "", () => layer.FitThickness = !layer.FitThickness, !layer.IsSubstrate);
        if (film)
        {
            Item(layer.IsGraded ? "Make uniform (remove grading)" : "Grade (index changes with depth)", "",
                () => { if (layer.IsGraded) layer.RemoveGrading(); else layer.Grade(5); });
            Item("Move up", "", () => model.MoveLayer(layer.Number, layer.Number + 1), layer.Number < films);
            Item("Move down", "", () => model.MoveLayer(layer.Number, layer.Number - 1), layer.Number > 1);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Remove layer", "", () => model.RemoveLayer(layer.Number), !layer.IsSubstrate);
        return menu;
    }

    private void Rename(ModelLayer layer, FrameworkElement? anchor)
    {
        var box = new TextBox { Text = layer.Name, MinWidth = 200 };
        var flyout = new Flyout { Content = box };
        void Commit()
        {
            flyout.Hide();
            if (box.Text.Trim() is { Length: > 0 } name && name != layer.Name) Edit(() => layer.Name = name);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { e.Handled = true; Commit(); }
            else if (e.Key == VirtualKey.Escape) { e.Handled = true; flyout.Hide(); }
        };
        flyout.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        flyout.ShowAt(anchor ?? (FrameworkElement)_stack);
    }

    // ---- model options ------------------------------------------------------------------------------------------------

    private FrameworkElement OptionsSection(FilmModel model)
    {
        var o = model.Options;
        var flyoutPanel = new StackPanel { MinWidth = 250 };
        void Check(string text, bool value, Action<bool> set)
        {
            var cb = new CheckBox { Content = text, IsChecked = value };
            cb.Click += (_, _) => Edit(() => set(cb.IsChecked == true));
            flyoutPanel.Children.Add(cb);
        }
        bool angleOffsetOn = _angleOffsetShown || model.Parameter("AngleOffset") is { } ao && (ao.Fit || ao.Value != 0);
        bool wavelengthShiftOn = _wavelengthShiftShown || model.Parameter("WavelengthShift") is { } ws && (ws.Fit || ws.Value != 0);
        Check("LED bandwidth correction", o.LedBandwidthCorrection, v => o.LedBandwidthCorrection = v);
        Check("Thickness non-uniformity", o.ThicknessNonUniformity, v => o.ThicknessNonUniformity = v);
        Check("Angle spread", o.AngleSpread, v => o.AngleSpread = v);
        Check("Angle offset", angleOffsetOn, v =>
        {
            _angleOffsetShown = v;
            if (!v) model.SetParameter("AngleOffset", 0, false); else Redraw();
        });
        Check("Backside reflection", o.BacksideReflection, v => o.BacksideReflection = v);
        Check("Fit depolarization", o.FitDepolarization, v => o.FitDepolarization = v);
        Check("Delta offset", o.DeltaOffset, v => o.DeltaOffset = v);
        // as the angle offset: no option flag, on while in use; the wavelengths it applies to are set in code
        // (model.Options.WavelengthShiftWavelengths)
        Check("Wavelength shift", wavelengthShiftOn, v =>
        {
            _wavelengthShiftShown = v;
            if (!v) model.SetParameter("WavelengthShift", 0, false); else Redraw();
        });

        var button = new DropDownButton { Content = "Options", Flyout = new Flyout { Content = flyoutPanel } };
        var panel = new StackPanel { Spacing = 6, Children = { button } };

        void Card(string title, Action off, params (string Key, string Label)[] keys)
        {
            var cells = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var (key, label) in keys)
            {
                var p = model.Parameters.FirstOrDefault(x => x.Key == key);
                if (p != null) cells.Children.Add(ParameterCell(new LabeledParameter(label, p)));
            }
            var close = SmallButton("", $"Switch {title.ToLowerInvariant()} off");
            close.Click += (_, _) => Edit(off);
            var g = new Grid { ColumnSpacing = 6 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new StackPanel { Children = { new TextBlock { Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, cells } });
            Grid.SetColumn(close, 1);
            g.Children.Add(close);
            panel.Children.Add(new Border
            {
                Padding = new Thickness(8, 6, 6, 6), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                Background = Look.CardBackground, BorderBrush = Look.CardStroke, Child = g,
            });
        }
        if (o.ThicknessNonUniformity) Card("Thickness non-uniformity", () => o.ThicknessNonUniformity = false, ("NonUniformityPct", "%"));
        if (o.AngleSpread) Card("Angle spread", () => o.AngleSpread = false, ("AngleSpread", "FWHM°"));
        if (angleOffsetOn) Card("Angle offset", () => { _angleOffsetShown = false; model.SetParameter("AngleOffset", 0, false); }, ("AngleOffset", "°"));
        if (o.BacksideReflection) Card("Backside reflection", () => o.BacksideReflection = false, ("BacksidePct", "%"));
        if (o.DeltaOffset) Card("Delta offset", () => o.DeltaOffset = false, ("DeltaOffset1", "1/λ"), ("DeltaOffset2", "1/λ²"));
        if (wavelengthShiftOn) Card("Wavelength shift", () => { _wavelengthShiftShown = false; model.SetParameter("WavelengthShift", 0, false); }, ("WavelengthShift", "nm"));
        return panel;
    }
}
