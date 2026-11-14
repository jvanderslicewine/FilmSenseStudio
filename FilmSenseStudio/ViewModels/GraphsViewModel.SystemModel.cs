#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Services;
using FilmSenseStudio.SystemModel;
using Microsoft.UI;
using Windows.UI;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// System Model plots: the instrument matrix vs wavelength (measured points, dashed model), a beam-splitter chip's
/// reflection and transmission, and - on the Dynamic tab - any fitted value, matrix element or temperature vs the
/// record's time or temperature, with FS-1's logged values dashed beside FS Studio's Fit-all-records values.
/// </summary>
public sealed partial class GraphsViewModel
{
    private static readonly Color[] ElementPalette =
    {
        Colors.DeepSkyBlue, Colors.Orange, Colors.MediumSpringGreen, Colors.Violet,
        Colors.Gold, Colors.Tomato, Colors.Aquamarine, Colors.HotPink,
        Colors.CornflowerBlue, Colors.Coral, Colors.LimeGreen, Colors.Orchid,
        Colors.Khaki, Colors.Salmon, Colors.Turquoise, Colors.Pink,
    };

    private static readonly string[] MatrixElementNames =
        Enumerable.Range(0, 16).Select(e => $"M{e / 4 + 1}{e % 4 + 1}").ToArray();

    private static readonly string[] SystemMatrixChannels =
        new[] { "All elements", "Detector 1", "Detector 2", "Detector 3", "Detector 4" }.Concat(MatrixElementNames).ToArray();

    private static readonly string[] BeamSplitterChannels =
        { "BS reflection: Rp, Rs", "BS transmission: Tp, Ts", "BS reflection: N, C, S", "BS transmission: N, C, S" };

    private static readonly string[] RecordScalars = { "Temperature", "Source temperature", "Align X", "Align Y" };

    /// <summary>X axis of the System Model plots vs record: 0 = time, 1 = temperature, 2 = source temperature.</summary>
    public int SystemXAxis { get; set; }

    private SystemModelState? _loggedFor;
    private int _loggedRecords;
    private Dictionary<string, double[]> _logged = new();

    /// <summary>FS-1's logged per-LED values for every record (computed once per file, again after a record is deleted).</summary>
    private Dictionary<string, double[]> Logged(SystemModelState s)
    {
        if (!ReferenceEquals(_loggedFor, s) || _loggedRecords != s.Data.Records.Count)
        {
            _logged = _session.SystemEngine?.LoggedSeries() ?? new Dictionary<string, double[]>();
            _loggedFor = s;
            _loggedRecords = s.Data.Records.Count;
        }
        return _logged;
    }

    private List<string> SystemDataParameters(SystemModelState s)
    {
        if (IsDynamicMode) return SystemDynamicNames(s);
        var list = new List<string>();
        if (_session.SystemActiveChip >= 0) list.AddRange(BeamSplitterChannels);
        list.AddRange(SystemMatrixChannels);
        return list;
    }

    /// <summary>Dynamic-tab quantities: Fit Diff, FS-1's straight-through Psi/Delta/P drift, each fitted or logged
    /// parameter, FS-1's other logged per-LED values, the measured matrix elements and the record's temperatures and alignment.</summary>
    private List<string> SystemDynamicNames(SystemModelState s)
    {
        var names = new List<string> { "Fit Diff" };
        var loggedCols = s.Data.Records.Count > 0 ? s.Data.Records[0].LedLogged : new Dictionary<string, double[]>();
        IEnumerable<string> LoggedLabels(bool drift) => InstrumentMatrixData.LoggedLedColumns
            .Where(c => c.Drift == drift && loggedCols.ContainsKey(c.Column)).Select(c => c.Label);
        names.AddRange(LoggedLabels(drift: true));
        var bases = new HashSet<string>(Logged(s).Keys.Select(SystemKeys.Base));
        if (s.LastBatch != null)
            foreach (var k in s.LastBatch.Series.Keys) bases.Add(SystemKeys.Base(k));
        bases.Remove("FitDiff");
        foreach (var sp in s.Parameters.All)
        {
            if (bases.Remove(sp.Key)) names.Add(sp.Label);
            for (int c = 0; c < sp.Coeffs.Count; c++)
                if (bases.Remove($"{sp.Key}.c{c}")) names.Add($"{sp.Label} c{c}");
        }
        names.AddRange(bases.OrderBy(b => b, StringComparer.Ordinal));   // beam-splitter chip parameters
        names.AddRange(LoggedLabels(drift: false));
        names.AddRange(MatrixElementNames);
        names.AddRange(RecordScalars);
        return names;
    }

    /// <summary>The value key behind a dynamic-tab name ("Detector rotation" → "RotDet").</summary>
    private static string SystemDynamicKey(SystemModelState s, string name)
    {
        if (name == "Fit Diff") return "FitDiff";
        foreach (var sp in s.Parameters.All)
        {
            if (name == sp.Label) return sp.Key;
            for (int c = 0; c < sp.Coeffs.Count; c++)
                if (name == $"{sp.Label} c{c}") return $"{sp.Key}.c{c}";
        }
        return name;
    }

    private static Color LedColor(int led) => AnglePalette[led % AnglePalette.Length];

    private string ForFile()
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(_session.LastFileName ?? string.Empty);
        return string.IsNullOrWhiteSpace(stem) ? string.Empty : $" for {stem}";
    }

    /// <summary>The instrument matrix vs wavelength (System chip), or the selected beam splitter's optics.</summary>
    private (List<PlotSeries> series, string xTitle, string dataTitle) BuildSystemSpectralSeries(SystemModelState s)
    {
        var series = new List<PlotSeries>();
        string p = SelectedDataParameter ?? string.Empty;
        var wl = s.Data.Wavelengths;
        var x = UnitConverter.WavelengthArrayToDisplay(wl);
        string xTitle = UnitConverter.WavelengthAxisTitle;

        if (Array.IndexOf(BeamSplitterChannels, p) >= 0)
            return BuildBeamSplitterSeries(p, x, xTitle);

        IEnumerable<int> elements = p == "All elements" ? Enumerable.Range(0, 16)
            : p.StartsWith("Detector ", StringComparison.Ordinal) && int.TryParse(p[9..], out int det) ? Enumerable.Range(4 * (det - 1), 4)
            : Array.IndexOf(MatrixElementNames, p) is int el and >= 0 ? new[] { el }
            : Enumerable.Empty<int>();

        var gen = _session.SystemGenerated;
        var rec = s.Record;
        bool simulation = s.Data.IsSimulation;
        foreach (int e in elements)
        {
            int r = e / 4, c = e % 4;
            string name = MatrixElementNames[e];
            var meas = new double[wl.Length];
            var model = new double[wl.Length];
            bool hasModel = gen.Length == wl.Length;
            for (int i = 0; i < wl.Length; i++)
            {
                meas[i] = rec.Matrices[i][r, c];
                if (hasModel && gen[i] != null) model[i] = gen[i][e];
                else hasModel = false;
            }

            // A simulation has no measurement: the model alone, solid, in the element's color.
            if (simulation)
            {
                if (hasModel)
                    series.Add(new PlotSeries
                    {
                        X = x, Y = model, Name = name, Color = ElementPalette[e],
                        Thickness = 2.0, MarkerSize = 6, YAxisLabel = "Matrix element",
                    });
                continue;
            }

            if (DifferenceMode && hasModel)
            {
                series.Add(new PlotSeries
                {
                    X = x, Y = meas.Select((m, i) => m - model[i]).ToArray(), Name = $"Δ {name}",
                    Color = ElementPalette[e], Thickness = 2.0, YAxisLabel = "Measured − model",
                });
                continue;
            }

            series.Add(new PlotSeries
            {
                X = x, Y = meas, Name = name, Color = ElementPalette[e],
                IsScatter = true, MarkerSize = 9, YAxisLabel = "Matrix element",
            });
            if (hasModel)
                series.Add(new PlotSeries
                {
                    X = x, Y = model, Name = $"/{name} Model", Color = GeneratedColor,
                    Thickness = 1.6, IsDashed = true, YAxisLabel = "Matrix element",
                });
        }

        string record = s.Data.Records.Count > 1 ? $", record {s.RecordIndex + 1}" : string.Empty;
        string what = simulation ? $"System matrix (simulation): {p}"
            : DifferenceMode ? $"Residual ({p}: measured − model)" : $"Instrument matrix: {p}";
        return (series, xTitle, $"{what}{ForFile()}{record}");
    }

    /// <summary>The selected beam splitter's reflection or transmission at each LED (at that LED's angle):
    /// p and s intensities, or N = −M12/M11, C = M33/M11, S = M34/M11 as the instrument model uses them.</summary>
    private (List<PlotSeries> series, string xTitle, string dataTitle) BuildBeamSplitterSeries(string p, double[] x, string xTitle)
    {
        var series = new List<PlotSeries>();
        int bs = _session.SystemActiveChip;
        var engine = _session.SystemEngine;
        if (engine == null || bs < 0) return (series, xTitle, p);

        var at = engine.BeamSplitterAtLeds(bs);
        bool refl = p.Contains("reflection", StringComparison.Ordinal);
        var pass = at.Select(a => refl ? a.R : a.T).ToArray();
        void Line(string name, Func<PassMueller, double> f, Color color, string axis) => series.Add(new PlotSeries
        {
            X = x, Y = pass.Select(f).ToArray(), Name = name, Color = color, Thickness = 2.2, MarkerSize = 7, YAxisLabel = axis,
        });

        if (p.EndsWith("Rp, Rs", StringComparison.Ordinal) || p.EndsWith("Tp, Ts", StringComparison.Ordinal))
        {
            string axis = refl ? "Reflectance" : "Transmittance";
            Line(refl ? "Rp" : "Tp", m => m.P + m.M, AnglePalette[0], axis);
            Line(refl ? "Rs" : "Ts", m => m.P - m.M, AnglePalette[1], axis);
        }
        else
        {
            Line("N", m => m.P != 0 ? -m.M / m.P : double.NaN, AnglePalette[0], "N, C, S");
            Line("C", m => m.P != 0 ? m.C / m.P : double.NaN, AnglePalette[2], "N, C, S");
            Line("S", m => m.P != 0 ? m.D / m.P : double.NaN, AnglePalette[1], "N, C, S");
        }

        double lo = at.Length > 0 ? at.Min(a => a.Aoi) : double.NaN, hi = at.Length > 0 ? at.Max(a => a.Aoi) : double.NaN;
        string angle = hi - lo < 0.005 ? $"{lo:0.00}°" : $"{lo:0.00}–{hi:0.00}°";
        string title = $"BS{bs + 1} {(refl ? "reflection" : "transmission")} at {angle}";
        return (series, xTitle, title);
    }

    /// <summary>
    /// A quantity vs record time (or temperature): FS Studio's Fit-all-records values solid and FS-1's logged values
    /// dashed in the same LED color, the measured matrix elements, or the record's temperatures. <paramref name="ledWavelengths"/>
    /// filters the LEDs (empty = all).
    /// </summary>
    public (List<PlotSeries> series, string xTitle, string dataTitle) BuildSystemDynamicSeries(string? name, IReadOnlyCollection<double> ledWavelengths)
    {
        var series = new List<PlotSeries>();
        var s = _session.CurrentSystemModel;
        string xTitle = SystemXAxis switch { 1 => "Temperature [°C]", 2 => "Source temperature [°C]", _ => "Time [h]" };
        if (s == null || string.IsNullOrEmpty(name)) return (series, xTitle, name ?? string.Empty);

        var recs = s.Data.Records;
        var wl = s.Data.Wavelengths;
        double[] x = recs.Select(r => SystemXAxis switch { 1 => r.Temperature, 2 => r.SourceTemperature, _ => r.TimeHours }).ToArray();
        bool scatter = SystemXAxis != 0;
        bool Show(int led) => ledWavelengths.Count == 0 || ledWavelengths.Any(w => Math.Abs(w - Math.Round(wl[led])) < 0.5);

        void Add(double[] y, double scale, string label, Color color, bool dashed, int count)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            for (int r = 0; r < Math.Min(count, Math.Min(x.Length, y.Length)); r++)
                if (double.IsFinite(x[r]) && double.IsFinite(y[r])) { xs.Add(x[r]); ys.Add(y[r] * scale); }
            if (xs.Count == 0) return;
            series.Add(new PlotSeries
            {
                X = xs.ToArray(), Y = ys.ToArray(), Name = label, Color = color,
                Thickness = dashed ? 1.4 : 2.0, IsDashed = dashed && !scatter,
                IsScatter = scatter, IsOutline = scatter && dashed, MarkerSize = 5, YAxisLabel = name,
            });
        }

        if (Array.IndexOf(RecordScalars, name) >= 0)
        {
            var y = recs.Select(r => name switch
            {
                "Temperature" => r.Temperature,
                "Source temperature" => r.SourceTemperature,
                "Align X" => r.AlignX,
                _ => r.AlignY,
            }).ToArray();
            Add(y, 1, name, AnglePalette[0], false, recs.Count);
            return (series, xTitle, $"{name}{ForFile()}");
        }

        int element = Array.IndexOf(MatrixElementNames, name);
        if (element >= 0)
        {
            for (int led = 0; led < wl.Length; led++)
                if (Show(led))
                    Add(recs.Select(r => r.Matrices[led][element / 4, element % 4]).ToArray(), 1, $"{wl[led]:0} nm", LedColor(led), false, recs.Count);
            return (series, xTitle, $"Measured {name}{ForFile()}");
        }

        // FS-1's other logged per-LED values (straight-through drift, waveplate, source): one solid line per LED.
        var column = InstrumentMatrixData.LoggedLedColumns.FirstOrDefault(c => c.Label == name).Column;
        if (column != null)
        {
            for (int led = 0; led < wl.Length; led++)
                if (Show(led))
                    Add(recs.Select(r => r.LedLogged.TryGetValue(column, out var v) && led < v.Length ? v[led] : double.NaN).ToArray(),
                        1, $"{wl[led]:0} nm", LedColor(led), false, recs.Count);
            return (series, xTitle, $"{name} (FS-1){ForFile()}");
        }

        string key = SystemDynamicKey(s, name);
        var batch = s.LastBatch;
        var logged = Logged(s);
        int done = batch?.Completed ?? 0;
        double scale = key == "FitDiff" ? 1000 : 1;   // Fit Diff ×1000, as everywhere in FS Studio
        bool anyStudio = false, anyFs1 = false;
        for (int led = 0; led < wl.Length; led++)
        {
            if (!Show(led)) continue;
            string k = $"{key}@{led}";
            bool studio = false;
            if (batch != null && batch.Series.TryGetValue(k, out var fy))
            {
                Add(fy, scale, $"{wl[led]:0} nm", LedColor(led), false, done);
                studio = anyStudio = true;
            }
            if (logged.TryGetValue(k, out var ly))
            {
                // Beside FS Studio's curve the dashed FS-1 curve stays out of the legend ("/"): one entry per LED.
                Add(ly, scale, (studio ? "/" : string.Empty) + $"FS-1 {wl[led]:0} nm", LedColor(led), true, recs.Count);
                anyFs1 = true;
            }
        }
        if (batch != null && batch.Series.TryGetValue(key, out var shared))
        {
            Add(shared, scale, "All LEDs", GeneratedColor, false, done);
            anyStudio = true;
        }
        if (key == "FitDiff" && batch != null)
        {
            Add(batch.FitDiff, scale, "All LEDs", GeneratedColor, false, done);
            anyStudio = true;
        }

        string legend = anyStudio && anyFs1 ? " (solid: FS Studio, dashed: FS-1)" : anyFs1 ? " (FS-1)" : string.Empty;
        return (series, xTitle, $"{name}{legend}{ForFile()}");
    }
}
