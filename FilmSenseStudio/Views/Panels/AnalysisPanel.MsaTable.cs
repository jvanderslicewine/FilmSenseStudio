using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// The MSA table (Options ▸ MSA table): every multi-sample (MSA) parameter, one row each, with its value and fit
/// star in each sample (one column per sample) and how many samples fit it. A value is edited in place (Enter or
/// clicking away commits); a click on a star fits it in that sample or not.
/// </summary>
public sealed partial class AnalysisPanel
{
    private bool _msaTableHooked;

    private void HookMsaTable()
    {
        if (_msaTableHooked) return;
        _msaTableHooked = true;
        var session = Services.AppServices.Analysis;
        session.ModelChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshMsaTable);
        session.SamplesChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshMsaTable);
        session.FitCompleted += (_, _) => DispatcherQueue.TryEnqueue(RefreshMsaTable);
        // Values move with every edit and generate; don't rebuild under a value being typed.
        session.GeneratedChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!MsaTableHasFocus()) RefreshMsaTable(); });
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LayerStackViewModel.ShowMsaTable)) RefreshMsaTable(); };
        RefreshMsaTable();
    }

    private bool MsaTableHasFocus()
        => XamlRoot != null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject f
           && IsDescendantOf(f, MsaTableHost);

    private static bool IsDescendantOf(DependencyObject? d, DependencyObject ancestor)
    {
        for (; d != null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, ancestor)) return true;
        return false;
    }

    /// <summary>The samples' models in order (the active one is the session's model), with their labels.</summary>
    private static List<(string Label, ModelObject Model)> MsaSampleModels()
    {
        var session = Services.AppServices.Analysis;
        var list = new List<(string, ModelObject)>();
        var samples = session.Store.Samples;
        if (samples.Count <= 1)
        {
            if (session.Model != null) list.Add(("This sample", session.Model));
            return list;
        }
        int active = session.Store.ActiveSampleIndex;
        for (int i = 0; i < samples.Count; i++)
        {
            var m = i == active ? session.Model : samples[i].Model;
            if (m == null) continue;
            string label = string.IsNullOrWhiteSpace(samples[i].Label) ? $"Sample {i + 1}" : samples[i].Label;
            list.Add((label, m));
        }
        return list;
    }

    private void RefreshMsaTable()
    {
        if (MsaTableHost == null) return;
        MsaTableHost.Children.Clear();
        MsaTableHost.RowDefinitions.Clear();
        MsaTableHost.ColumnDefinitions.Clear();
        if (!_vm.ShowMsaTable) return;

        var session = Services.AppServices.Analysis;
        var model = session.Model;
        var samples = MsaSampleModels();
        if (model == null || samples.Count == 0) return;

        // The MSA parameters of the active model, top layer first (model settings last).
        var all = Optimization.Optimize.CollectAllParamsForModel(model);
        var rows = all.Where(kv => kv.Value.Ref.IsMSA)
            .Select(kv => (kv.Key, Fp: kv.Value,
                Number: kv.Value.LayerIndex >= 0 && kv.Value.LayerIndex < Optimization.Optimize.TotalLayerCount(model)
                    ? LayerFactory.DisplayNumber(model, kv.Value.LayerIndex) : int.MaxValue))
            .OrderBy(r => r.Number).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();

        if (rows.Count == 0)
        {
            MsaTableHost.Children.Add(new TextBlock
            {
                Text = "No MSA parameters yet. Add one above, Ctrl+right-click a parameter, or tick MSA in its settings, to give it its own value in each sample.",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brush("TextFillColorSecondaryBrush"),
            });
            return;
        }

        // Each sample's parameters by key, so the same parameter is found in every sample.
        var perSample = samples.Select(s => Optimization.Optimize.CollectAllParamsForModel(s.Model)).ToList();

        // Samples (positions) down, parameters across: a column of sample names, then one column per parameter.
        MsaTableHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var _ in rows) MsaTableHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Header: each parameter's name over its layer, lined up with the values under it (past the star).
        MsaTableHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Place(Header("Sample"), 0, 0, bottom: true);
        for (int c = 0; c < rows.Count; c++)
        {
            var fp = rows[c].Fp;
            string layer = fp.LayerIndex < 0 ? "Model"
                : fp.LayerIndex < Optimization.Optimize.TotalLayerCount(model) ? LayerFactory.DisplayLabel(model, fp.LayerIndex)
                : $"Layer {fp.LayerIndex}";
            string name = MsaColumnName(model, fp);
            // The name ("Thickness.1": the parameter and its layer's number; the full layer in its tooltip), then a
            // trash can on the same line: no longer multi-sample (shared by all samples again).
            var nameLine = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Margin = new Thickness(StarSlot, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            var title = Header(name);
            title.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(title, $"{(fp.LayerIndex < 0 ? fp.Name : FriendlyParamName(fp.ParamKey))}  ·  {layer}");
            nameLine.Children.Add(title);
            var remove = new Button
            {
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 },
            };
            ToolTipService.SetToolTip(remove, "Remove from the MSA table: shared by all samples again (the active sample's value)");
            var param = fp.Ref;
            remove.Click += (_, _) =>
            {
                param.IsMSA = false;
                Services.AppServices.Analysis.SyncSharedParametersToAllSamples();
                _vm.RefreshAfterExternalEdit();
                _vm.FitStatus = $"{name} is shared by all samples again.";
                RefreshMsaTable();
            };
            nameLine.Children.Add(remove);
            Place(nameLine, 0, c + 1);
        }

        for (int s = 0; s < samples.Count; s++)
        {
            int gridRow = s + 1;
            MsaTableHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(new TextBlock
            {
                Text = samples[s].Label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush("TextFillColorSecondaryBrush"),
            }, gridRow, 0);
            for (int c = 0; c < rows.Count; c++)
                if (perSample[s].TryGetValue(rows[c].Key, out var sp))
                    Place(Cell(sp.Ref, rows[c].Key), gridRow, c + 1);
        }
    }

    /// <summary>
    /// The table's Add: every parameter that is fit now (and not yet MSA, not coupled), one submenu per layer, top
    /// first; picking one makes it multi-sample.
    /// </summary>
    /// <summary>Auto MSA on the loaded samples: thickness per sample, then the parameters that differ between them.</summary>
    private async void MsaAuto_Click(object sender, RoutedEventArgs e)
    {
        var session = Services.AppServices.Analysis;
        if (session.Store.Count < 2)
        {
            _vm.FitStatus = "Auto MSA needs data from two or more samples (Append FS Data).";
            return;
        }

        if (sender is Control c) c.IsEnabled = false;
        try
        {
            var dq = DispatcherQueue;
            var r = await session.AutoMsaAsync(t => dq.TryEnqueue(() => _vm.FitStatus = t), System.Threading.CancellationToken.None);
            if (r != null)
                _vm.FitStatus = $"Auto MSA: per sample thickness{(r.Added.Count > 0 ? ", " + string.Join(", ", r.Added) : "")}. " +
                                $"RMSE {r.MseBefore:F2} → {r.MseAfter:F2}.";
            RefreshMsaTable();
        }
        catch (OperationCanceledException)
        {
            _vm.FitStatus = "Auto MSA stopped.";   // data was measured or opened meanwhile: it loads now
        }
        catch (System.Exception ex)
        {
            Services.AppLog.Error("Auto MSA failed", ex);
            _vm.FitStatus = $"Auto MSA failed: {ex.Message}";
        }
        finally
        {
            if (sender is Control c2) c2.IsEnabled = true;
        }
    }

    private void MsaAdd_Click(object sender, RoutedEventArgs e)
    {
        var model = Services.AppServices.Analysis.Model;
        if (model == null || sender is not FrameworkElement anchor) return;
        if (!CanToggleMsa(false)) { _vm.FitStatus = MsaNeedsSamples; return; }   // as Ctrl+right-click: only with several samples
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom };
        var candidates = Optimization.Optimize.CollectAllParamsForModel(model)
            .Where(kv => kv.Value.Ref.Fit && !kv.Value.Ref.IsMSA && string.IsNullOrEmpty(kv.Value.Ref.CoupledTo))
            .Select(kv => (kv.Key, Fp: kv.Value,
                Number: kv.Value.LayerIndex >= 0 && kv.Value.LayerIndex < Optimization.Optimize.TotalLayerCount(model)
                    ? LayerFactory.DisplayNumber(model, kv.Value.LayerIndex) : int.MaxValue))
            .ToList();
        if (candidates.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = "No fit parameters to add (fit one first, or all are MSA)", IsEnabled = false });
        }
        else
        {
            foreach (var layer in candidates.GroupBy(c => c.Fp.LayerIndex).OrderBy(g => g.First().Number))
            {
                var first = layer.First().Fp;
                string title = first.LayerIndex < 0 ? "Model settings"
                    : first.LayerIndex < Optimization.Optimize.TotalLayerCount(model) ? LayerFactory.DisplayLabel(model, first.LayerIndex)
                    : $"Layer {first.LayerIndex}";
                var sub = new MenuFlyoutSubItem { Text = title };
                foreach (var c in layer.OrderBy(c => c.Key, StringComparer.Ordinal))
                {
                    var param = c.Fp.Ref;
                    string name = c.Fp.LayerIndex < 0 ? c.Fp.Name : FriendlyParamName(c.Fp.ParamKey);
                    var item = new MenuFlyoutItem { Text = $"{name}  =  {param.Value.ToString("G6", CultureInfo.CurrentCulture)}" };
                    item.Click += (_, _) =>
                    {
                        param.IsMSA = true;
                        Services.AppServices.Analysis.SyncSharedParametersToAllSamples();
                        _vm.RefreshAfterExternalEdit();
                        _vm.FitStatus = $"{name} is multi-sample (MSA): its own value in each sample.";
                        RefreshMsaTable();
                    };
                    sub.Items.Add(item);
                }
                menu.Items.Add(sub);
            }
        }
        menu.ShowAt(anchor);
    }

    /// <summary>The star's slot before each value (the headings start past it, over the values).</summary>
    private const double StarSlot = 15;

    /// <summary>
    /// A column's name: the parameter, then its layer's number as the stack shows it ("Thickness.1", "A.2"); an
    /// oscillator's carries its number before the layer ("Amp1.2": oscillator 1 of layer 2). Model settings: the name.
    /// </summary>
    private static string MsaColumnName(ModelObject model, Optimization.FitParameter fp)
    {
        if (fp.LayerIndex < 0) return fp.Name;
        string p = fp.ParamKey;
        var m = System.Text.RegularExpressions.Regex.Match(p, @"^Osc(\d+)\.(.+)$");
        if (m.Success) p = $"{m.Groups[2].Value}{int.Parse(m.Groups[1].Value) + 1}";
        return fp.LayerIndex < Optimization.Optimize.TotalLayerCount(model)
            ? $"{p}.{LayerFactory.DisplayNumber(model, fp.LayerIndex)}"
            : p;
    }

    /// <summary>"Osc0.Amp" as the layer editor names it ("Amp.1"); other keys as they are.</summary>
    private static string FriendlyParamName(string key)
    {
        var m = System.Text.RegularExpressions.Regex.Match(key, @"^Osc(\d+)\.(.+)$");
        return m.Success ? $"{m.Groups[2].Value}.{int.Parse(m.Groups[1].Value) + 1}" : key;
    }

    private void Place(FrameworkElement e, int row, int col, bool bottom = false)
    {
        if (bottom) e.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetRow(e, row);
        Grid.SetColumn(e, col);
        MsaTableHost.Children.Add(e);
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private static TextBlock Header(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = Brush("TextFillColorSecondaryBrush"),
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// <summary>
    /// One sample's value, a parameter like those in the layer editor: the fit star, then the value (bold when fit).
    /// Click: its settings (value, bounds, fit, coupling); right-click: fit in this sample or not; Ctrl+right-click:
    /// no longer multi-sample; Shift+wheel: nudge (Ctrl+Shift finer, Alt+Shift coarser); highlighted under the pointer.
    /// </summary>
    private FrameworkElement Cell(Parameter p, string key)
    {
        bool coupled = !string.IsNullOrEmpty(p.CoupledTo);
        var star = new Microsoft.UI.Xaml.Shapes.Path
        {
            Width = 9,
            Height = 9,
            Margin = new Thickness(0, 0, StarSlot - 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            Fill = Brush("FsAccentBrush"),
            Opacity = p.Fit ? 1 : 0,
            Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry),
                "M5 0 C5.35 3.15 6.85 4.65 10 5 C6.85 5.35 5.35 6.85 5 10 C4.65 6.85 3.15 5.35 0 5 C3.15 4.65 4.65 3.15 5 0 Z"),
        };
        var value = new TextBlock
        {
            Text = p.Value.ToString("G6", CultureInfo.CurrentCulture),
            FontFamily = Services.AppFonts.Mono,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = LayerLook.Weight(p.Fit),
            Foreground = LayerLook.Value(p.Fit),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(star);
        row.Children.Add(value);
        if (coupled)
            row.Children.Add(new FontIcon { Glyph = "\uE71B", FontSize = 11, Margin = new Thickness(4, 0, 0, 0), Foreground = Brush("AccentTextFillColorPrimaryBrush") });

        var cell = new Border
        {
            Child = row,
            Padding = new Thickness(0, 3, 14, 3),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            CornerRadius = new CornerRadius(4),
        };
        ToolTipService.SetToolTip(cell, coupled ? "Coupled: click to change or unlink."
            : "Click: value, fit bounds, coupling.  Right-click: fit in this sample on / off.  Ctrl+right-click: no longer multi-sample.  Shift+wheel: nudge.");
        cell.PointerEntered += (_, _) => cell.Background = Brush("SubtleFillColorSecondaryBrush");
        cell.PointerExited += (_, _) => cell.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        // Shift+wheel nudges it, with the layer editor's steps (handledEventsToo: the panel's scroller can't eat it).
        cell.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            if (coupled) return;
            var mods = e.KeyModifiers;
            if (StepMultiplier((mods & Windows.System.VirtualKeyModifiers.Shift) != 0,
                    (mods & Windows.System.VirtualKeyModifiers.Control) != 0,
                    (mods & Windows.System.VirtualKeyModifiers.Menu) != 0) is not double mult) return;
            int delta = e.GetCurrentPoint(cell).Properties.MouseWheelDelta;
            if (delta == 0) return;
            double step = p.Unit == "%" ? 0.1 : 0.01;
            double v = p.Value + Math.Sign(delta) * mult * step * Services.ScrollSensitivity.Multiplier;
            p.Value = Math.Clamp(v, Math.Min(p.Min, p.Max), Math.Max(p.Min, p.Max));
            value.Text = p.Value.ToString("G6", CultureInfo.CurrentCulture);
            _vm.RefreshAfterExternalEdit();
            e.Handled = true;
        }), handledEventsToo: true);
        cell.Tapped += async (_, e) =>
        {
            e.Handled = true;
            try
            {
                if (coupled) ShowCouplingFlyout(cell, (p, AfterMsaTableEdit));
                else await EditParameterAsync(p, AfterMsaTableEdit, anchor: cell);
            }
            catch (Exception ex) { Services.AppLog.Error("Opening an MSA value's settings failed", ex); }
        };
        cell.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            if (coupled) return;
            if (CtrlDown())
            {
                // The designation is the active model's (the samples follow it).
                var model = Services.AppServices.Analysis.Model;
                if (model != null && Optimization.Optimize.CollectAllParamsForModel(model).TryGetValue(key, out var master))
                {
                    master.Ref.IsMSA = false;
                    _vm.RefreshAfterExternalEdit();
                    AfterMsaToggled(FriendlyParamName(master.ParamKey), false);
                }
                return;
            }
            p.Fit = !p.Fit;
            AfterMsaTableEdit();
        };
        return cell;
    }

    /// <summary>A value or fit flag changed in the table: the layer rows, plots and table follow.</summary>
    private void AfterMsaTableEdit()
    {
        _vm.RefreshAfterExternalEdit();
        DispatcherQueue.TryEnqueue(RefreshMsaTable);
    }
}
