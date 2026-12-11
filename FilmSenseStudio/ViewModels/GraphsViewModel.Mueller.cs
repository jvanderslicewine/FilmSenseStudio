#nullable enable
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Data;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// A Mueller matrix measurement on the Spectral tab. Its Data Type picks what the tab shows: Mueller Matrix, the elements
/// of the 4×4 matrix, measured as points with the model's as curves; or NCS, the isotropic sample's N, C, S on the usual
/// channels. It starts on what the fit is to, and follows the Analysis window's Modeling option when that changes
/// (<see cref="FollowModeling"/>): the elements with Mueller matrix modeling, N, C, S with standard modeling. The model is
/// the one chosen on the Mueller Matrix tab (<see cref="Analysis.AnalysisSession.MuellerModel"/>): by default the layer
/// model's matrix (<see cref="LayerMuellerModel"/>: the 4×4 model's with Mueller matrix modeling; with standard modeling the
/// isotropic matrix of its N, C, S, m12 = m21 = −N, m22 = 1, m33 = m44 = C, m34 = −m43 = S, times the degree of
/// polarization, 0 off the diagonal blocks); or the polarizer or the waveplate fitted to the matrix, which exist
/// only at the LEDs. Its columns 1–3 are drawn as the measurement sees them, with the fourth column folded in by the source's small
/// circular part where the LED was solved for 12 elements (<see cref="MuellerData.FoldedElement"/>). m11 is 1 (the
/// normalization). With the source waveplate rotator (firmware 9.15) the fourth column is measured too and drawn as the others
/// are; without it (a linear polarizer makes no circular input) it shows the model's own. A straight-through measurement is
/// the same, in transmission: its N, C, S are those of the beam through the sample (air: N = 0, C = 1, S = 0).
/// </summary>
public sealed partial class GraphsViewModel
{
    private const string AllMuellerElements = "All";
    private const string DiagonalMuellerElements = "Diagonals";
    private const string OffDiagonalMuellerElements = "Off Diagonals";
    private const string MuellerAxisLabel = "Element (normalized to M11)";
    private const string ModelLegendName = "model";

    /// <summary>All, Diagonals (the 2×2 diagonal blocks: m11 m12 m21 m22, m33 m34 m43 m44), Off Diagonals (the blocks
    /// between them: m13 m14 m23 m24, m31 m32 m41 m42, 0 for an isotropic sample), then each element m11 … m44.</summary>
    private static readonly string[] MuellerChannels =
        new[] { AllMuellerElements, DiagonalMuellerElements, OffDiagonalMuellerElements }.Concat(
            Enumerable.Range(0, 16).Select(e => MuellerData.ElementName(e / 4, e % 4))).ToArray();

    /// <summary>Data Type of a Mueller matrix measurement on the Spectral tab: false = NCS, true = Mueller Matrix (its
    /// elements).</summary>
    [ObservableProperty]
    private bool _muellerElements;

    // What the fit was to when the Data Type last followed it (null: not yet).
    private bool? _dataTypeFollowed;

    /// <summary>The Data Type follows what the fit is to when that changes: the elements with Mueller matrix modeling,
    /// N, C, S with standard modeling. In between it stays where the user put it, through other measurements too.</summary>
    public void FollowModeling()
    {
        if (!_session.MeasuredIsMuellerNcs) return;
        bool elements = _session.FitsMuellerElements;
        if (_dataTypeFollowed == elements) return;
        _dataTypeFollowed = elements;
        MuellerElements = elements;
    }

    // The Spectral tab's last channel on each of its two menus, so that a new measurement (which clears the screen and swaps
    // the menu twice) or a Data Type switch comes back to it (RebuildDataParametersCore).
    private string _muellerChannel = AllMuellerElements;
    private string _ncsChannel = "Psi";
    private static readonly HashSet<string> NcsChannels = new() { "Psi", "Delta", "N", "C", "S", "DOP", "R", "T" };

    private void RememberSpectralChannel(string? value)
    {
        // A rebuild's own choice (its fallback, or the ComboBox's transient null) isn't the user's.
        if (_rebuildingDataParameters || string.IsNullOrEmpty(value) || IsDynamicMode || IsTrajectory
            || _session.CurrentSystemModel is not null) return;
        if (MuellerChannels.Contains(value)) _muellerChannel = value;
        else if (NcsChannels.Contains(value)) _ncsChannel = value;
    }

    partial void OnMuellerElementsChanged(bool value)
    {
        RebuildDataParameters(resetSelection: false);   // the other type's menu, at its last channel (else its first)
        SeriesInvalidated?.Invoke();
    }

    /// <summary>The Spectral tab shows the Mueller matrix elements: Data Type = Mueller Matrix, or a measurement without
    /// N, C, S (no LED of it could be solved).</summary>
    public bool ShowsMuellerElements => _session.CurrentMueller is not null && (MuellerElements || !_session.MeasuredIsMuellerNcs);

    private static List<string> MuellerDataParameters() => MuellerChannels.ToList();

    private static bool MuellerChannelHas(string channel, int row, int col) => channel switch
    {
        AllMuellerElements => true,
        DiagonalMuellerElements => MuellerData.InDiagonalBlock(row, col),
        OffDiagonalMuellerElements => !MuellerData.InDiagonalBlock(row, col),
        _ => MuellerData.ElementName(row, col) == channel,
    };

    /// <summary>The empty Mueller graph (e.g. a fourth-column element before there's a model): elements on −1…1.</summary>
    private static EmptyAxesSpec MuellerEmptyAxes() => EmptyAxesSpec.Spectral("N") with { Y1Label = MuellerAxisLabel };

    private (List<PlotSeries> series, string xTitle, string dataTitle) BuildMuellerSpectralSeries(MuellerData d)
    {
        var series = new List<PlotSeries>();
        string p = SelectedDataParameter ?? string.Empty;
        // The LEDs with a solved matrix (one the instrument skips, its no-UV setting, has none and isn't plotted).
        var leds = Enumerable.Range(0, d.Wavelengths.Length).Where(m => double.IsFinite(d.Element(m, 0, 0))).ToArray();
        var x = UnitConverter.WavelengthArrayToDisplay(leds.Select(m => d.Wavelengths[m]).ToArray());

        var elements = new List<(int Row, int Col)>();
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                if (MuellerChannelHas(p, i, j)) elements.Add((i, j));

        // The chosen model's matrix (the Mueller Matrix tab's Model), its columns 1–3 folded in as the measurement's are. As on
        // the other channels: Difference mode is measured − model at the LEDs; Smooth Plot draws the isotropic model on its
        // dense grid. The element model is always its LED-averaged curve, as on the Mueller Matrix tab (dotted in the element's
        // colour with Smooth Plot); the polarizer and the waveplate exist only at the LEDs: dashed segments joining them.
        var atLeds = _session.MuellerModelAtLeds;
        bool element = _session.MuellerModel == Analysis.MuellerModelKind.Element;
        bool smooth = SmoothPlot && (element
            || (_session.MuellerModel == Analysis.MuellerModelKind.Isotropic && _session.SmoothGeneratedData != null));
        var curve = _session.MuellerModelCurve(smooth || element);
        bool difference = DifferenceMode && atLeds is not null;
        var ledIndex = new Dictionary<double, int>();
        if (atLeds is not null)
            for (int k = 0; k < atLeds.Wavelengths.Length; k++) ledIndex.TryAdd(atLeds.Wavelengths[k], k);
        double CurveValue(int k, int i, int j) => j >= MuellerData.Columns ? curve!.Element(k, i, j)
            : MuellerData.FoldedElement(curve!, k, i, j, d.FoldInAt(curve!.Wavelengths[k]));

        // One legend entry, "model", for every model curve (they share the name, so it shows or hides them all): first an
        // entry-only series in the model's line style with no points, so the swatch isn't any one element's colour.
        if (curve is not null && !difference && elements.Count > 0)
            series.Add(new PlotSeries
            {
                X = System.Array.Empty<double>(), Y = System.Array.Empty<double>(), Name = ModelLegendName, Color = GeneratedColor,
                Thickness = 2.2, IsDashed = !smooth, LineStyle = smooth ? PlotLineStyle.Dot : PlotLineStyle.Solid, YAxisLabel = MuellerAxisLabel,
            });

        // The fourth column is measured where some LED was solved for all 16 elements (a source waveplate run); NaN at the others.
        bool column4 = d.HasColumn4;
        double Measured(int m, int i, int j) => d.IsMeasured(m, j) ? d.Element(m, i, j) : double.NaN;
        foreach (var (i, j) in elements)
        {
            string name = MuellerData.ElementName(i, j);
            var color = ElementPalette[4 * i + j];
            bool measured = j < MuellerData.Columns || column4;   // otherwise the fourth column: the model's only
            if (measured)
            {
                var y = leds.Select(m => Measured(m, i, j)).ToArray();   // m11 = 1
                if (difference)
                    y = leds.Select(m => ledIndex.TryGetValue(d.Wavelengths[m], out int k)
                        ? Measured(m, i, j) - MuellerData.FoldedElement(atLeds!, k, i, j, d.FoldInOf(m)) : double.NaN).ToArray();
                series.Add(new PlotSeries
                {
                    X = x, Y = y, Name = difference ? $"{name} − model" : name, Color = color,
                    IsScatter = true, MarkerSize = 9, YAxisLabel = difference ? "Measured − model" : MuellerAxisLabel,
                });
            }
            if (difference || curve is null) continue;
            series.Add(new PlotSeries
            {
                X = UnitConverter.WavelengthArrayToDisplay(curve.Wavelengths),
                Y = Enumerable.Range(0, curve.Wavelengths.Length).Select(k => CurveValue(k, i, j)).ToArray(),
                // As the other channels draw the model: dashed white, or dotted in the element's colour as a smooth curve
                // (the fourth column's too: it is the model alone). All named "model": the one legend entry above.
                Name = ModelLegendName,
                Color = smooth ? color : GeneratedColor,
                Thickness = 2.2,
                IsDashed = !smooth,
                LineStyle = smooth ? PlotLineStyle.Dot : PlotLineStyle.Solid,
                YAxisLabel = MuellerAxisLabel,
            });
        }

        string geometry = d.Geometry == MuellerGeometry.StraightThrough ? " (straight-through)" : string.Empty;
        string note = elements.Count == 1 && elements[0].Col == MuellerData.Columns && !column4
            ? (difference ? " (not measured: nothing to subtract the model from)"
                : curve is not null ? " (not measured: the model's)"
                : " (not measured; the model's, once there is one: the Mueller Matrix tab's Model)")
            : string.Empty;
        return (series, UnitConverter.WavelengthAxisTitle, $"Mueller matrix{geometry}: {p}{note}{ForFile()}");
    }
}
