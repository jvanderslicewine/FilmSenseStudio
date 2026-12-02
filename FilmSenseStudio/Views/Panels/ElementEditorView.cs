using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Elements;
using FilmSenseStudio.Services;
using FilmSenseStudio.Views.Dialogs;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// The Analysis panel's editor for a Mueller element model (a retarder or a polarizer, <see cref="ElementModel"/>): it takes
/// the layer stack's place while the model is one. Each term (retardance, fast axis, rotary power; a polarizer's axis and its
/// concept's terms) is a group with its mode (per LED, constant, smooth, fringes) and its parameters as text cells, as the
/// layer editor's: left-click opens the parameter's settings, right-click toggles Fit (a fit value has the accent star and
/// is semibold), Shift+wheel nudges it. Built in code from the model and rebuilt when its structure changes (a mode, the
/// concept, another model); values follow each parameter's changes.
/// </summary>
public sealed class ElementEditorView : UserControl
{
    private readonly AnalysisSession _session = AppServices.Analysis;
    private readonly StackPanel _root = new() { Spacing = 10, Padding = new Thickness(0, 0, 12, 12) };
    private readonly TextBlock _rms = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _ledRms = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };

    // The rms lines live in one panel made once: a rebuild clears the root (detaching it) and adds it back. (Putting the
    // TextBlocks in a new panel each time throws 0x800F1000: they would still be the old panel's children.)
    private readonly StackPanel _status = new() { Spacing = 2 };
    private readonly List<(Parameter P, PropertyChangedEventHandler H)> _hooks = new();
    private readonly List<Action> _periodRefresh = new();   // the fringe terms' period lines
    private DispatcherQueueTimer? _nudgeGenerate;            // a Shift+wheel spin generates once it pauses
    private ElementModel? _built;
    private bool _building;

    private const string StarData = "M5 0 C5.35 3.15 6.85 4.65 10 5 C6.85 5.35 5.35 6.85 5 10 C4.65 6.85 3.15 5.35 0 5 C3.15 4.65 4.65 3.15 5 0 Z";

    public ElementEditorView()
    {
        _ledRms.Foreground = Brush("TextFillColorSecondaryBrush");
        _status.Children.Add(_rms);
        _status.Children.Add(_ledRms);
        Content = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _root,
        };
        _session.ModelChanged += (_, _) => DispatcherQueue.TryEnqueue(RebuildIfShown);
        _session.ElementChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateStatus);
        // A measurement loaded or cleared: the header's note and (other LEDs) the per-LED cells change, so rebuild.
        _session.MuellerChanged += (_, _) => DispatcherQueue.TryEnqueue(RebuildIfShown);
        Loaded += (_, _) => Rebuild();
    }

    private static Brush Brush(string key)
    {
        try { if (Application.Current.Resources[key] is Brush b) return b; }
        catch { /* a missing theme key: the fallback below */ }
        return new SolidColorBrush(key == "FsAccentBrush" ? Microsoft.UI.Colors.IndianRed : Microsoft.UI.Colors.Gray);
    }

    private void RebuildIfShown()
    {
        if (_session.Element is not { } el) { Unhook(); _built = null; _root.Children.Clear(); return; }
        Rebuild();
    }

    /// <summary>Builds the editor for the current element model.</summary>
    public void Rebuild()
    {
        Unhook();
        _root.Children.Clear();
        var el = _session.Element;
        _built = el;
        if (el == null) return;
        _building = true;
        try
        {
            BuildHeader(el);
            foreach (var t in el.ActiveTerms) _root.Children.Add(BuildTerm(el, t));
            _root.Children.Add(BuildOptions(el));
            _root.Children.Add(_status);
        }
        finally
        {
            _building = false;
        }
        UpdateStatus();
    }

    private void Unhook()
    {
        foreach (var (p, h) in _hooks) p.PropertyChanged -= h;
        _hooks.Clear();
        _periodRefresh.Clear();
    }

    private void BuildHeader(ElementModel el)
    {
        var title = new TextBlock { Text = el.Kind == ElementKind.Retarder ? "Retarder" : "Polarizer", FontSize = 14, FontWeight = FontWeights.SemiBold };
        var info = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            Text = el.Kind == ElementKind.Retarder
                ? "An ideal retarder (retardance δ, fast axis θ) followed by an optical rotation ρ, as FS-1's Retardance model, fitted to the "
                  + "Mueller matrix measurement. Each term per LED, constant, smooth in wavelength, or as fringes (an offset and a cosine in "
                  + "1/λ: their Peaks across the fringe range, amplitude and phase)."
                : "A polarizer with one kind of non-ideality at a time, fitted to the Mueller matrix measurement.",
        };
        var head = new StackPanel { Spacing = 2, Children = { title, info } };
        _root.Children.Add(head);

        if (el.Kind == ElementKind.Polarizer)
        {
            var combo = new ComboBox { FontSize = 12, MinWidth = 240, Header = "Polarizer concept" };
            foreach (PolarizerConcept c in Enum.GetValues<PolarizerConcept>()) combo.Items.Add(ElementModel.ConceptName(c));
            combo.SelectedIndex = (int)el.Concept;
            var help = new TextBlock
            {
                FontSize = 11, TextWrapping = TextWrapping.Wrap, Text = ElementModel.ConceptHelp(el.Concept),
                Foreground = Brush("TextFillColorSecondaryBrush"),
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (_building || combo.SelectedIndex < 0) return;
                _session.SetElementConcept((PolarizerConcept)combo.SelectedIndex);
            };
            _root.Children.Add(new StackPanel { Spacing = 4, Children = { combo, help } });
        }

        if (_session.CurrentMueller is null)
            _root.Children.Add(new TextBlock
            {
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("FsAccentBrush"),
                Text = "No Mueller matrix measurement is open: measure one (Measurement panel, Mueller Matrix) or open one to fit this model to.",
            });
    }

    private static string ModeName(ElementTerm t, TermMode m) => m switch
    {
        TermMode.PerLed => "Per LED",
        TermMode.Constant => "Constant",
        TermMode.Smooth => t.IsRetardance ? "Dispersion (retardation nm)" : "Smooth (in 500/λ)",
        _ => "Fringes",
    };

    private FrameworkElement BuildTerm(ElementModel el, ElementTerm t)
    {
        var label = new TextBlock { Text = t.Label, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(label, t.Help);
        var mode = new ComboBox { FontSize = 12, MinWidth = 150, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var m in t.Modes) mode.Items.Add(ModeName(t, m));
        mode.SelectedIndex = t.Modes.IndexOf(t.Mode);
        ToolTipService.SetToolTip(mode, "How the term varies with wavelength: per LED (an independent value at each), constant, smooth "
            + "(c0 + c1·(500/λ) + c2·(500/λ)²; a retardance as its retardation in nm, δ = 360°·R/λ), or fringes "
            + "(c0 + c1·(500/λ) + A·cos(2π·Peaks·u + φ), u running in 1/λ from 1 at the fringe range's short end to 0 at its long end).");
        mode.SelectionChanged += (_, _) =>
        {
            if (_building || mode.SelectedIndex < 0) return;
            _session.SetElementTermMode(t, t.Modes[mode.SelectedIndex]);
        };
        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(label);
        Grid.SetColumn(mode, 1);
        head.Children.Add(mode);

        var cells = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 124, Margin = new Thickness(0, 2, 0, 0) };
        foreach (var p in t.Active())
        {
            var follow = p == t.Peaks ? el.PeaksFollow(t) : null;
            cells.Children.Add(follow != null ? FollowCell(follow) : Cell(el, t, p));
        }

        var box = new StackPanel { Spacing = 2, Padding = new Thickness(8, 6, 8, 8), CornerRadius = new CornerRadius(4), Background = LayerLook.Shade(0, false) };
        box.Children.Add(head);
        box.Children.Add(cells);
        if (t.Mode == TermMode.Fringes)
        {
            var text = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFillColorSecondaryBrush") };
            void Refresh()
            {
                double span = el.FringeSpan;
                double peaks = el.PeaksFor(t);
                text.Text = peaks > 0 && span > 0
                    ? $"Peaks {peaks:0.##} across {el.FringeLoNm:0}–{el.FringeHiNm:0} nm: a period of {600 * 600 * span / peaks:0.#} nm at 600 nm, {el.FringeLoNm * el.FringeLoNm * span / peaks:0.#} nm at {el.FringeLoNm:0} nm."
                    : $"Peaks across {el.FringeLoNm:0}–{el.FringeHiNm:0} nm (searched over its range in steps of its grid step when it fits).";
            }
            Refresh();
            // A fit, a Peaks edit (its own, or the fast axis's it follows) or a range change (UpdateStatus) changes it.
            var peaksParam = el.PeaksFollow(t)?.Peaks ?? t.Peaks;
            PropertyChangedEventHandler h = (_, _) => DispatcherQueue.TryEnqueue(Refresh);
            peaksParam.PropertyChanged += h;
            _hooks.Add((peaksParam, h));
            _periodRefresh.Add(Refresh);
            box.Children.Add(text);
        }
        return box;
    }

    private static string Symbol(ElementTerm t) => t.Key switch
    {
        ElementModel.RetardanceKey or ElementModel.PlateRetKey => "δ",
        ElementModel.AxisKey => "θ",
        ElementModel.RotationKey => "ρ",
        ElementModel.DiattenuationKey => "D",
        ElementModel.PolarizationKey => "P",
        ElementModel.GammaInKey => "γ in",
        ElementModel.GammaOutKey => "γ out",
        ElementModel.CoherentReKey => "a′",
        ElementModel.CoherentImKey => "a″",
        ElementModel.LeakKey => "ε",
        ElementModel.PyKey => "py",
        ElementModel.PlateOffsetKey => "Δθ",
        ElementModel.InRetKey => "δ in",
        ElementModel.InOffsetKey => "Δθ in",
        ElementModel.OutRetKey => "δ out",
        ElementModel.OutOffsetKey => "Δθ out",
        _ => t.Key,
    };

    private static string CellName(ElementModel el, ElementTerm t, Parameter p)
    {
        if (p == t.Constant) return Symbol(t);
        int led = t.PerLed.IndexOf(p);
        if (led >= 0) return led < el.LedWavelengths.Length ? $"{el.LedWavelengths[led]:0} nm" : $"LED {led + 1}";
        if (t.Mode == TermMode.Fringes && p == t.C0) return "offset";
        if (t.Mode == TermMode.Fringes && p == t.C1) return "slope";
        return ElementFitter.Label(p) switch { "Amplitude" => "amp", "Peaks" => "peaks", "Phase" => "phase", var s => s };
    }

    private static string Unit(ElementTerm t, Parameter p)
    {
        if (p == t.Peaks) return "";
        if (p == t.Phase) return "°";
        if (p == t.C0 || p == t.C1 || p == t.C2) return t.SeriesUnit == "°" ? "°" : t.SeriesUnit == "" ? "" : " " + t.SeriesUnit;
        return t.Unit;
    }

    private static string Format(double v)
    {
        if (!double.IsFinite(v)) return "—";
        double a = Math.Abs(v);
        string s = a != 0 && (a < 1e-3 || a >= 1e6) ? v.ToString("0.####E+0", CultureInfo.CurrentCulture) : v.ToString("G5", CultureInfo.CurrentCulture);
        return s;
    }

    private FrameworkElement Cell(ElementModel el, ElementTerm t, Parameter p)
    {
        var star = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load($"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='9' Height='9' Stretch='Uniform' Data='{StarData}' />");
        star.Fill = Brush("FsAccentBrush");
        star.VerticalAlignment = VerticalAlignment.Center;
        var name = new TextBlock { Text = CellName(el, t, p), FontSize = 13, Foreground = Brush("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        var value = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { star, name, value } };
        var cell = new Border { Child = row, Padding = new Thickness(2, 3, 6, 3), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), CornerRadius = new CornerRadius(3) };
        string unit = Unit(t, p);

        void Refresh()
        {
            value.Text = Format(p.Value) + unit;
            star.Opacity = p.Fit ? 1 : 0;
            value.Foreground = LayerLook.Value(p.Fit);
            value.FontWeight = LayerLook.Weight(p.Fit);
            ToolTipService.SetToolTip(cell, $"{ElementFitter.ResultName(el, p)} = {p.Value.ToString("G8", CultureInfo.CurrentCulture)}{unit}"
                + $"{(p.Fit ? " (fit)" : "")}\nClick: value, bounds and grid step · Right-click: fit on/off · Shift+wheel: nudge"
                + (p == t.Peaks ? "\nPeaks with a grid step is searched over its range first when it fits (fringes faster than the LED spacing fit the LEDs at many Peaks)." : ""));
        }
        Refresh();
        PropertyChangedEventHandler h = (_, _) => DispatcherQueue.TryEnqueue(Refresh);
        p.PropertyChanged += h;
        _hooks.Add((p, h));

        cell.PointerEntered += (_, _) => cell.Background = LayerLook.SelectedShade;
        cell.PointerExited += (_, _) => cell.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        cell.Tapped += async (_, e) =>
        {
            e.Handled = true;
            var dialog = new EditParameterDialog(p, showMsa: false, unit.Trim(), canCouple: false)
            {
                XamlRoot = XamlRoot,
                Title = $"Edit Parameter - {ElementFitter.ResultName(el, p)}",
                StepImpliesFit = false,   // the element fit searches only a fitted parameter: a held Peaks keeps its step
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) await _session.GenerateAsync();
        };
        cell.RightTapped += async (_, e) =>
        {
            e.Handled = true;
            p.Fit = !p.Fit;
            await _session.GenerateAsync();   // the undo point
        };
        cell.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((s, e) =>
        {
            var mods = e.KeyModifiers;
            if ((mods & Windows.System.VirtualKeyModifiers.Shift) == 0) return;
            double mult = (mods & Windows.System.VirtualKeyModifiers.Control) != 0 ? 1.0
                : (mods & Windows.System.VirtualKeyModifiers.Menu) != 0 ? 100.0 : 10.0;
            int delta = e.GetCurrentPoint(cell).Properties.MouseWheelDelta;
            if (delta == 0) return;
            e.Handled = true;
            // A ratio term (D, P, γ, ε, py: bounds within ±1.2) steps finely whatever its value; angles, retardations, Peaks by 0.01.
            bool ratio = unit == "" && p != t.Peaks && Math.Max(Math.Abs(t.Constant.Min), Math.Abs(t.Constant.Max)) <= 1.2;
            double small = ratio ? 0.0001 : 0.01;
            double v = p.Value + Math.Sign(delta) * mult * small * ScrollSensitivity.Multiplier;
            if (p.Max > p.Min) v = Math.Clamp(v, p.Min, p.Max);
            p.Value = v;
            // One generate (and undo point) once the spin pauses, not one per tick.
            if (_nudgeGenerate == null)
            {
                _nudgeGenerate = DispatcherQueue.CreateTimer();
                _nudgeGenerate.Interval = TimeSpan.FromMilliseconds(250);
                _nudgeGenerate.IsRepeating = false;
                _nudgeGenerate.Tick += async (_, _) => await _session.GenerateAsync();
            }
            _nudgeGenerate.Stop();
            _nudgeGenerate.Start();
        }), handledEventsToo: true);
        return cell;
    }

    /// <summary>The rotary power's Peaks while it follows the fast axis's (shared fringes).</summary>
    private FrameworkElement FollowCell(ElementTerm source)
    {
        var text = new TextBlock
        {
            Text = $"peaks = {source.Label.ToLowerInvariant()}", FontSize = 13, Foreground = Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(15, 3, 6, 3),
        };
        ToolTipService.SetToolTip(text, "Shared with the fast axis's fringes (Options: turn sharing off to fit its own)");
        return text;
    }

    private FrameworkElement BuildOptions(ElementModel el)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = "Options", FontSize = 13, FontWeight = FontWeights.SemiBold });
        var bw = new CheckBox { Content = "LED bandwidth", IsChecked = el.LedBandwidth, FontSize = 12 };
        ToolTipService.SetToolTip(bw, "The model at each LED is averaged over the LED's band (its lineshape; the factory FS-8 lineshape where the "
            + "measurement has none), so fringes as fast as a band wash out as they do in the measurement. The plots and Mueller views' "
            + "smooth curves are what an LED centred at each wavelength would read; the plots' \"Without LED bands\" adds the model "
            + "itself, dashed. Off: the model itself everywhere.");
        bw.Click += (_, _) => _session.SetElementOptions(ledBandwidth: bw.IsChecked == true);
        panel.Children.Add(bw);
        if (el.Kind == ElementKind.Retarder)
        {
            var share = new CheckBox { Content = "Rotary power fringes use the fast axis's Peaks", IsChecked = el.SharePeaks, FontSize = 12 };
            ToolTipService.SetToolTip(share, "A compound (zero-order) plate's axis and rotation swing with the same period: one Peaks for both "
                + "(each keeps its own amplitude and phase). Off: the rotary power fits its own Peaks.");
            share.Click += (_, _) => _session.SetElementOptions(sharePeaks: share.IsChecked == true);
            panel.Children.Add(share);
        }

        var lo = new NumberBox { Header = "Fringe range from (nm)", Value = el.FringeLoNm, Minimum = 100, Maximum = 3000, FontSize = 12, MinWidth = 120, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var hi = new NumberBox { Header = "to (nm)", Value = el.FringeHiNm, Minimum = 100, Maximum = 3000, FontSize = 12, MinWidth = 100, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        void Apply(NumberBox edited)
        {
            if (_building) return;
            if (!(double.IsFinite(lo.Value) && double.IsFinite(hi.Value) && hi.Value > lo.Value))
            {
                // Not a range: the box goes back to the model's (which keeps its range).
                DispatcherQueue.TryEnqueue(() => edited.Value = edited == lo ? el.FringeLoNm : el.FringeHiNm);
                return;
            }
            if (lo.Value != el.FringeLoNm || hi.Value != el.FringeHiNm)
                _session.SetElementOptions(fringeLo: lo.Value, fringeHi: hi.Value);
        }
        lo.ValueChanged += (_, _) => Apply(lo);
        hi.ValueChanged += (_, _) => Apply(hi);
        ShiftWheel.Attach(lo, hi);
        SelectAllOnFocus.Attach(lo, hi);
        ToolTipService.SetToolTip(lo, "The range the fringes' Peaks count across (by default the LEDs' range); from must be below to");
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { lo, hi } });
        return panel;
    }

    private void UpdateStatus()
    {
        if (_session.Element is not { } el)
        {
            _rms.Text = "";
            _ledRms.Text = "";
            return;
        }
        if (!ReferenceEquals(el, _built)) { Rebuild(); return; }
        foreach (var refresh in _periodRefresh) refresh();
        double r = _session.ElementRmse;
        _rms.Text = _session.CurrentMueller is null ? "No measurement to compare with."
            : double.IsFinite(r) ? $"RMSE ×1000: {r * 1000:0.000} (measured − model, every measured element but m11)" : "RMSE: —";
        var per = _session.ElementLedRms;
        var w = el.LedWavelengths;
        _ledRms.Text = per.Length == 0 ? "" : "Per LED ×1000: " + string.Join("   ", per.Select((x, k) =>
            $"{(k < w.Length ? w[k].ToString("0", CultureInfo.CurrentCulture) : (k + 1).ToString(CultureInfo.CurrentCulture))}: {(double.IsFinite(x) ? (x * 1000).ToString("0.00", CultureInfo.CurrentCulture) : "—")}"));
    }
}
