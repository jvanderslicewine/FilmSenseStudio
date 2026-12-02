#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Model.Elements;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// A retarder or polarizer model in the Graphs panel (its own tab, named after it): one quantity at a time against wavelength,
/// the model as an LED centred at each wavelength would read it (<see cref="Analysis.AnalysisSession.ElementConvolved"/>) as a
/// line ("Without LED bands" adds the model itself, finely sampled, dashed), and each LED's own value from the measured matrix
/// (each LED fitted on its own, <see cref="Analysis.AnalysisSession.ElementLedValues"/>) as markers with ±1σ bars.
/// </summary>
public sealed partial class GraphsPanel
{
    private string? _elementMenuShown;
    private bool _syncingElementCombo;
    private bool _elementEnergyAxis;   // the eV axis was on when a search plot turned it off

    // The menu's last entries: the last fit's grid searches (rms vs Peaks, …), after the quantities.
    private const string SearchPrefix = "Search: ";

    // The quantity chosen per kind (static: the graphs keep it as the user clicks around).
    private static readonly Dictionary<string, string> s_elementQuantity = new();

    /// <summary>One plottable quantity: its menu label, axis title, the model's value at a wavelength, each LED's measured
    /// value and 1σ, its period (180° for an axis or a rotation: measured values join the model's branch), and the terms it
    /// comes from (measured only while one of them fits: a held term's values are the model's own; null: always measured).</summary>
    private sealed record ElementQuantity(string Label, string Axis, Func<ElementModel, double, double> Model,
        Func<ElementLedValues, int, (double V, double E)> Measured, double Period = 0, string[]? Terms = null);

    private static ElementQuantity TermQuantity(string label, string axis, string key, double period = 0) => new(label, axis,
        (el, w) => el.Term(key) is { } t ? t.Value(w, -1, el) : double.NaN,
        (lv, k) => (Get(lv.Values, key, k), Get(lv.Errors, key, k)), period, new[] { key });

    /// <summary>The measurement determines the quantity: one of its terms has a parameter set to Fit.</summary>
    private static bool IsMeasured(ElementModel el, ElementQuantity q) =>
        q.Terms == null || q.Terms.Any(key => el.Term(key)?.Active().Any(p => p.Fit) == true);

    private static double Get(Dictionary<string, double[]> d, string key, int k) =>
        d.TryGetValue(key, out var a) && k < a.Length ? a[k] : double.NaN;

    private static List<ElementQuantity> ElementQuantities(ElementModel el)
    {
        var list = new List<ElementQuantity>();
        if (el.Kind == ElementKind.Retarder)
        {
            list.Add(TermQuantity("Retardance (°)", "Retardance δ [°]", ElementModel.RetardanceKey));
            list.Add(new ElementQuantity("Retardation (nm)", "Retardation δ·λ/360° [nm]", (m, w) => m.Retardation(w),
                (lv, k) => (k < lv.Retardation.Length ? lv.Retardation[k] : double.NaN,
                            Get(lv.Errors, ElementModel.RetardanceKey, k) * (k < lv.Wavelengths.Length ? lv.Wavelengths[k] : double.NaN) / 360),
                Terms: new[] { ElementModel.RetardanceKey }));
            list.Add(TermQuantity("Fast axis (°)", "Fast axis θ [°]", ElementModel.AxisKey, 180));
            list.Add(TermQuantity("Rotary power (°)", "Rotary power ρ [°]", ElementModel.RotationKey, 180));
            list.Add(TermQuantity("Diattenuation", "Diattenuation D", ElementModel.DiattenuationKey));
            list.Add(TermQuantity("Polarization", "Polarization P", ElementModel.PolarizationKey));
            list.Add(DepolarizationQuantity());
            return list;
        }
        list.Add(TermQuantity("Axis (°)", "Transmission axis θ [°]", ElementModel.AxisKey, 180));
        // |D| comes from the concept's leakage (an ideal polarizer with retarders has |D| = 1 whatever the measurement says).
        var leak = el.Concept switch
        {
            PolarizerConcept.Leaky => new[] { ElementModel.LeakKey },
            PolarizerConcept.KleimGamma => new[] { ElementModel.LeakKey, ElementModel.CoherentReKey, ElementModel.CoherentImKey },
            PolarizerConcept.General => new[] { ElementModel.PyKey },
            _ => Array.Empty<string>(),
        };
        list.Add(new ElementQuantity("Diattenuation |D|", "Diattenuation |D|", (m, w) => m.Diattenuation(w),
            (lv, k) => (k < lv.Diattenuation.Length ? lv.Diattenuation[k] : double.NaN, double.NaN), Terms: leak));
        list.Add(new ElementQuantity("Extinction ratio", "Extinction ratio Tmax/Tmin", (m, w) => m.ExtinctionRatio(w),
            (lv, k) => (k < lv.Diattenuation.Length && lv.Diattenuation[k] < 1 - ElementModel.IdealD ? (1 + lv.Diattenuation[k]) / (1 - lv.Diattenuation[k]) : double.NaN, double.NaN),
            Terms: leak));
        switch (el.Concept)
        {
            case PolarizerConcept.KleimGamma:
                list.Add(TermQuantity("Entrance γ (°)", "Entrance ellipticity γin [°] (m14 = sin 2γ)", ElementModel.GammaInKey));
                list.Add(TermQuantity("Exit γ (°)", "Exit ellipticity γout [°] (m41 = sin 2γ)", ElementModel.GammaOutKey));
                list.Add(TermQuantity("Leak ε", "Leak ε (incoherent intensity)", ElementModel.LeakKey));
                list.Add(TermQuantity("Coherent leak a′", "Coherent leak a′ (m33 = m44 ≈ 2a′)", ElementModel.CoherentReKey));
                list.Add(TermQuantity("Coherent leak a″", "Coherent leak a″ (m34 = −m43 ≈ 2a″)", ElementModel.CoherentImKey));
                break;
            case PolarizerConcept.Leaky:
                list.Add(TermQuantity("Leak ε", "Leak ε (Tmin/Tmax, incoherent)", ElementModel.LeakKey));
                break;
            case PolarizerConcept.General:
                list.Add(TermQuantity("py", "py (px = 1)", ElementModel.PyKey));
                break;
            case PolarizerConcept.RetarderBoth:
                list.Add(TermQuantity("Entrance retardance (°)", "Entrance retarder's retardance δ [°]", ElementModel.InRetKey));
                list.Add(TermQuantity("Exit retardance (°)", "Exit retarder's retardance δ [°]", ElementModel.OutRetKey));
                list.Add(TermQuantity("Entrance axis offset (°)", "Entrance retarder axis − polarizer axis [°]", ElementModel.InOffsetKey, 180));
                list.Add(TermQuantity("Exit axis offset (°)", "Exit retarder axis − polarizer axis [°]", ElementModel.OutOffsetKey, 180));
                break;
            default:
                list.Add(TermQuantity("Retardance (°)", "Retarder's retardance δ [°]", ElementModel.PlateRetKey));
                list.Add(new ElementQuantity("Retardation (nm)", "Retarder's retardation [nm]", (m, w) => m.Retardation(w),
                    (lv, k) => (Get(lv.Values, ElementModel.PlateRetKey, k) * (k < lv.Wavelengths.Length ? lv.Wavelengths[k] : double.NaN) / 360,
                                Get(lv.Errors, ElementModel.PlateRetKey, k) * (k < lv.Wavelengths.Length ? lv.Wavelengths[k] : double.NaN) / 360),
                    Terms: new[] { ElementModel.PlateRetKey }));
                list.Add(TermQuantity("Axis offset (°)", "Retarder axis − polarizer axis [°]", ElementModel.PlateOffsetKey, 180));
                break;
        }
        list.Add(DepolarizationQuantity());
        return list;
    }

    /// <summary>The depolarization index √((Σ mᵢⱼ² − 1)/3) (1: non-depolarizing, Σ mᵢⱼ² = 4): the model's own (1 unless it
    /// depolarizes), measured at each LED solved for all 16 elements, and LED-averaged (how much a band washes the model out).</summary>
    private static ElementQuantity DepolarizationQuantity() => new("Depolarization index", "Depolarization index √((Σm²−1)/3)",
        (m, w) => m.Matrix(w) is var x ? ElementFitter.DepolarizationIndex((i, j) => x[i, j]) : double.NaN,
        (lv, k) => (k < lv.DepolarizationIndex.Length ? lv.DepolarizationIndex[k] : double.NaN, double.NaN));

    private static string ElementKey(ElementModel el) => el.Kind == ElementKind.Retarder ? "Retarder" : $"Polarizer.{el.Concept}";

    /// <summary>The element tab follows the model: shown with a retarder or polarizer model (named after it), gone otherwise;
    /// its quantity menu rebuilt for the kind and concept; the plot redrawn when it is on screen.</summary>
    private void OnElementModelChanged()
    {
        var el = _session.Element;
        if (el == null)
        {
            TabElement.Visibility = Visibility.Collapsed;
            if (PlotSelector.SelectedItem == TabElement) PlotSelector.SelectedItem = TabSpectral;
            _elementMenuShown = null;
            return;
        }
        bool first = TabElement.Visibility != Visibility.Visible;
        TabElement.Visibility = Visibility.Visible;
        TabElement.Text = el.Name;
        var labels = ElementQuantities(el).Select(q => q.Label)
            .Concat(_session.ElementSearches.Select(s => SearchPrefix + s.Name)).ToList();
        string menu = string.Join("|", labels);
        if (menu != _elementMenuShown)
        {
            _elementMenuShown = menu;
            _syncingElementCombo = true;
            try
            {
                string? current = ElementQuantityCombo.SelectedItem as string;
                ElementQuantityCombo.Items.Clear();
                foreach (var l in labels) ElementQuantityCombo.Items.Add(l);
                string? want = current != null && labels.Contains(current) ? current
                    : s_elementQuantity.TryGetValue(ElementKey(el), out var saved) ? saved : null;
                int idx = want != null ? labels.IndexOf(want) : 0;
                ElementQuantityCombo.SelectedIndex = Math.Max(0, idx);
            }
            finally
            {
                _syncingElementCombo = false;
            }
        }
        // A new element model: show its tab (the Mueller tab stays a click away).
        if (first && _session.CurrentMueller != null && PlotSelector.SelectedItem != TabMueller) PlotSelector.SelectedItem = TabElement;
        if (ElementPlot.Visibility == Visibility.Visible) RefreshElementPlot();
    }

    private void ElementRawToggle_Click(object sender, RoutedEventArgs e) => RefreshElementPlot();

    private void ElementQuantityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingElementCombo || _session.Element is not { } el || ElementQuantityCombo.SelectedItem is not string label) return;
        s_elementQuantity[ElementKey(el)] = label;
        RefreshElementPlot();
    }

    private void RefreshElementPlot()
    {
        var el = _session.Element;
        if (el == null) return;
        // A grid search: the rms at each value of the searched parameter (the aliases of a fringe fit), the fitted value marked.
        if (ElementQuantityCombo.SelectedItem is string sel && sel.StartsWith(SearchPrefix, StringComparison.Ordinal)
            && _session.ElementSearches.FirstOrDefault(s => SearchPrefix + s.Name == sel) is { } search)
        {
            // Its axis is the searched value, not a wavelength: no photon-energy axis (back on for the wavelength quantities).
            if (ElementPlot.ShowEnergyScale) { _elementEnergyAxis = true; ElementPlot.ShowEnergyScale = false; }
            ElementPlot.XReferenceLines.Clear();
            var fitted = el.ActiveParameters().Select(t => t.P).FirstOrDefault(p => ElementFitter.ResultName(el, p) == search.Name);
            if (fitted != null) ElementPlot.XReferenceLines.Add((fitted.Value, $"fit {fitted.Value:0.##}", null));
            var rms = search.Rms.Select(r => r * 1000).ToArray();
            ElementPlot.SetSeriesAndRedraw(new[]
            {
                new PlotSeries { Name = "RMSE ×1000 (everything else fitted at each step)", X = search.Values, Y = rms, Color = Colors.DeepSkyBlue, Thickness = 1.5 },
                new PlotSeries { Name = "/steps", X = search.Values, Y = rms, Color = Colors.DeepSkyBlue, IsScatter = true, MarkerSize = 4 },
            }, search.Name, "RMSE ×1000");
            return;
        }
        if (_elementEnergyAxis) { _elementEnergyAxis = false; ElementPlot.ShowEnergyScale = true; }
        ElementPlot.XReferenceLines.Clear();
        var qs = ElementQuantities(el);
        int qi = Math.Clamp(ElementQuantityCombo.SelectedIndex, 0, qs.Count - 1);
        var q = qs[qi];

        var leds = (_session.CurrentMueller?.Wavelengths ?? el.LedWavelengths).Where(double.IsFinite).ToArray();
        if (leds.Length == 0) leds = el.LedWavelengths;
        if (leds.Length == 0) { ElementPlot.SetSeriesAndRedraw(Array.Empty<PlotSeries>(), "Wavelength [nm]", q.Axis); return; }
        double lo = leds.Min() - 10, hi = leds.Max() + 10;
        var series = new List<PlotSeries>();

        // The model as an LED centred at each wavelength reads it (averaged over the band, then that matrix's own value): the
        // measurement is LED-averaged too, so this is the curve it is compared with. Without it yet (computed in the background
        // after each generate), or with "Without LED bands", the model itself at each single wavelength, dashed.
        bool raw = ElementRawToggle.IsChecked == true;
        bool haveConvolved = _session.ElementConvolved is { Wavelengths.Length: > 1 };
        if (raw || !haveConvolved)
        {
            var grid = ElementMuellerModel.SmoothGrid(el, lo, hi);
            var y = grid.Select(w => Safe(() => q.Model(el, w))).ToArray();
            series.Add(new PlotSeries
            {
                Name = "Model without LED bands", X = grid, Y = y, Color = Colors.DeepSkyBlue, Thickness = 1.5,
                LineStyle = PlotLineStyle.Dash,
            });
        }
        if (_session.ElementConvolved is { } cv && cv.Wavelengths.Length > 1)
        {
            var cx = new List<double>();
            var cy = new List<double>();
            for (int g = 0; g < cv.Wavelengths.Length; g++)
            {
                var (v, _) = Safe2(() => q.Measured(cv, g));
                if (!double.IsFinite(v)) continue;
                double w = cv.Wavelengths[g];
                if (q.Period > 0)
                {
                    double mv = Safe(() => q.Model(el, w));
                    if (double.IsFinite(mv)) v += q.Period * Math.Round((mv - v) / q.Period);
                }
                cx.Add(w);
                cy.Add(v);
            }
            if (cx.Count > 1)
                series.Add(new PlotSeries { Name = "Model (LED-averaged)", X = cx.ToArray(), Y = cy.ToArray(), Color = Colors.DeepSkyBlue, Thickness = 2 });
        }

        // A held term isn't measured (its per-LED values would be the model's own): no markers.
        if (_session.ElementLedValues is { } lv && _session.CurrentMueller != null && IsMeasured(el, q))
        {
            var xs = new List<double>();
            var ys = new List<double>();
            var es = new List<double>();
            for (int k = 0; k < lv.Wavelengths.Length; k++)
            {
                var (v, e) = Safe2(() => q.Measured(lv, k));
                if (!double.IsFinite(v)) continue;
                double w = lv.Wavelengths[k];
                if (q.Period > 0)
                {
                    // An axis or a rotation is the same 180° on: the branch nearest the model there.
                    double mv = Safe(() => q.Model(el, w));
                    if (double.IsFinite(mv)) v += q.Period * Math.Round((mv - v) / q.Period);
                }
                xs.Add(w);
                ys.Add(v);
                es.Add(double.IsFinite(e) ? e : 0);
            }
            if (xs.Count > 0)
                series.Add(new PlotSeries
                {
                    Name = "Measured (each LED)", X = xs.ToArray(), Y = ys.ToArray(), YError = es.ToArray(),
                    Color = Colors.Orange, IsScatter = true, MarkerSize = 8,
                });
        }
        ElementPlot.SetSeriesAndRedraw(series, "Wavelength [nm]", q.Axis);

        static double Safe(Func<double> f)
        {
            try { return f(); } catch { return double.NaN; }
        }

        static (double, double) Safe2(Func<(double, double)> f)
        {
            try { return f(); } catch { return (double.NaN, double.NaN); }
        }
    }
}
