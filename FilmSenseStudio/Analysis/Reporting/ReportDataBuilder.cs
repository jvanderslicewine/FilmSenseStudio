#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Windows.UI;

namespace FilmSenseStudio.Analysis.Reporting;

/// <summary>The built report: its content, and the plots still to be rendered into its figures (UI thread).</summary>
public sealed class ReportBuild
{
    public ReportDocument Document { get; } = new();

    public List<(FigureBlock Block, PlotRenderRequest Request)> Plots { get; } = new();
}

/// <summary>
/// Gathers the Analysis Report's content from the session. Everything is computed on copies: the reported point is
/// evaluated with <see cref="AnalysisSession.EvaluatePoint"/> (values and 90 % limits without moving any value), map
/// and dynamic points use the model their fit started from, and the live model and selections are never touched.
/// </summary>
public static class ReportDataBuilder
{
    private static readonly Color PsiColor = Color.FromArgb(255, 0xA6, 0x19, 0x2E);
    private static readonly Color DeltaColor = Color.FromArgb(255, 0xC9, 0x9A, 0x06);
    private static readonly Color ModelColor = Color.FromArgb(255, 40, 40, 40);
    private static readonly Color NColor = Color.FromArgb(255, 0xD9, 0x48, 0x0F);
    private static readonly Color KColor = Color.FromArgb(255, 0x1C, 0x7E, 0xD6);

    private static readonly Color[] Palette =
    {
        Color.FromArgb(255, 0x1C, 0x7E, 0xD6), Color.FromArgb(255, 0xE8, 0x59, 0x0C), Color.FromArgb(255, 0x2B, 0x8A, 0x3E),
        Color.FromArgb(255, 0x86, 0x2E, 0x9C), Color.FromArgb(255, 0xC2, 0x25, 0x5C), Color.FromArgb(255, 0x0B, 0x72, 0x85),
        Color.FromArgb(255, 0x5C, 0x94, 0x0D), Color.FromArgb(255, 0xA6, 0x19, 0x2E),
    };

    private static readonly string[] HardwareQuantities = { "X-Align", "Y-Align", "Avg Intensity", "Intensity" };

    /// <summary>At most this many wavelengths in the raw-data-vs-time plot (a readable legend).</summary>
    public const int MaxTimeWavelengths = 8;

    // ---- Defaults and choices ----------------------------------------------

    public static ReportKind DetectKind(AnalysisSession s)
    {
        // A map first: selecting several map points also fills the multi-sample store.
        if (s.CurrentMap != null) return ReportKind.Map;
        if (s.DynamicPointCount > 1) return ReportKind.Dynamic;
        if (s.Store.Count > 1 || s.HasIntensitySamples) return ReportKind.MultiSample;
        return ReportKind.Single;
    }

    public static ReportOptions Defaults(AnalysisSession s, MapViewModel mapVm)
    {
        var kind = DetectKind(s);
        var o = new ReportOptions
        {
            Kind = kind,
            Raw = kind switch
            {
                ReportKind.Map => RawChannel.Psi,
                ReportKind.Dynamic => RawChannel.Delta,
                _ => RawChannel.PsiDelta,
            },
        };

        o.OpticalLayers.AddRange(AvailableLayers(s).Where(l => l.Default).Select(l => l.Index));
        o.Quantities.AddRange(AvailableQuantities(s, mapVm, kind).Where(q => q.Default).Select(q => q.Key));

        if (kind == ReportKind.Map && s.CurrentMap is { } map)
        {
            o.PointIndex = DefaultMapPoint(map);
            o.MapWavelengthIndex = NearestIndex(map.Wavelengths, 632.8);
        }
        else if (kind == ReportKind.Dynamic && s.CurrentDynamic is { } dyn)
        {
            o.PointIndex = DefaultDynamicPoint(s);
            o.TimeWavelengths.AddRange(DefaultTimeWavelengths(dyn.Wavelengths));
        }

        return o;
    }

    /// <summary>The map point nearest the wafer center (the detected circle's center, else the origin).</summary>
    public static int DefaultMapPoint(MapData map)
    {
        double cx = map.HasCircleOutline ? map.OutlineCenterX : 0, cy = map.HasCircleOutline ? map.OutlineCenterY : 0;
        int best = 0;
        double bestD = double.PositiveInfinity;
        for (int i = 0; i < map.Points.Count; i++)
        {
            double dx = map.Points[i].X - cx, dy = map.Points[i].Y - cy, d = dx * dx + dy * dy;
            if (d < bestD) { bestD = d; best = i; }
        }

        return best;
    }

    /// <summary>The last time point with a fit result, else the last time point.</summary>
    public static int DefaultDynamicPoint(AnalysisSession s)
    {
        int n = s.DynamicPointCount;
        if (s.DynamicFitResults is { } r && r.Count == n && r.Series.TryGetValue("RMSE", out var fd))
            for (int i = n - 1; i >= 0; i--)
                if (i < fd.Length && double.IsFinite(fd[i])) return i;
        return Math.Max(0, n - 1);
    }

    private static IEnumerable<int> DefaultTimeWavelengths(double[] wl)
    {
        if (wl.Length <= MaxTimeWavelengths) return Enumerable.Range(0, wl.Length);
        return new[] { 400.0, 500.0, 632.8, 800.0 }.Select(t => NearestIndex(wl, t)).Distinct();
    }

    public static int NearestIndex(double[] values, double target)
    {
        int best = 0;
        for (int i = 1; i < values.Length; i++)
            if (Math.Abs(values[i] - target) < Math.Abs(values[best] - target)) best = i;
        return best;
    }

    /// <summary>Layers whose optical constants can be plotted; by default the parameterized films (not the substrate,
    /// roughness, coupled or tabulated layers).</summary>
    public static List<(int Index, string Label, bool Default)> AvailableLayers(AnalysisSession s)
    {
        var list = new List<(int, string, bool)>();
        var layers = s.Model?.Layers;
        if (layers == null) return list;
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            var l = layers[i];
            bool def = !l.IsSubstrate && l.Material is not (EMAModel { IsRoughness: true } or CoupledModel or TabulatedModel);
            list.Add((i, $"{l.Name} (L{i}){(l.IsSubstrate ? " — substrate" : "")}", def));
        }

        return list;
    }

    /// <summary>
    /// Results that can be shown across the map or vs time: fitted parameters (on by default), the Additional
    /// Parameters and the RMSE (off by default). A map with only the file's stored results offers those instead.
    /// </summary>
    public static List<(string Key, string Label, bool Default)> AvailableQuantities(AnalysisSession s, MapViewModel mapVm, ReportKind kind)
    {
        var list = new List<(string, string, bool)>();
        if (kind == ReportKind.Map && s.CurrentMap is { } map)
        {
            if (map.HasAppFitResults)
            {
                foreach (var q in mapVm.ResultQuantities)
                {
                    if (HardwareQuantities.Contains(q)) continue;
                    list.Add((q, MapLabel(s, mapVm, q), map.FitResultNames.Contains(q)));
                }
            }
            else
            {
                foreach (var q in map.ParamNames)
                    list.Add((q, MapLabel(s, mapVm, q), q != "CorrAngle"));
            }
        }
        else if (kind == ReportKind.Dynamic && s.DynamicFitResults is { } r)
        {
            var fitted = r.Series.Keys.Where(k => k != "RMSE").ToList();
            foreach (var k in fitted)
                list.Add((k, DynamicLabel(s, k), true));
            foreach (var d in DerivedNumbers(r.FitModel ?? s.Model, null))
                if (!fitted.Contains(d.Name))
                    list.Add((d.Name, d.Unit.Length > 0 ? $"{d.Name} [{DerivedUnit(d.Unit)}]" : d.Name, false));
            if (r.Series.ContainsKey("RMSE")) list.Add(("RMSE", "RMSE", false));
        }

        return list;
    }

    private static string MapLabel(AnalysisSession s, MapViewModel mapVm, string q)
    {
        string unit = mapVm.UnitFor(q);
        string name = s.FriendlyParameterName(q);
        return unit.Length > 0 ? $"{name} [{unit}]" : name;
    }

    private static string DynamicLabel(AnalysisSession s, string key)
    {
        string unit = ResultUnits.For(key, s.Model).Unit;
        string name = s.FriendlyParameterName(key);
        return unit.Length > 0 ? $"{name} [{unit}]" : name;
    }

    private static string DerivedUnit(string unit) => unit == "nm" ? UnitConverter.ThicknessSuffix : unit;

    private static List<DerivedQuantities.Number> DerivedNumbers(ModelObject model, EllipsometryData? data) =>
        AdditionalParameters.Definitions.Count == 0 || model == null
            ? new List<DerivedQuantities.Number>()
            : DerivedQuantities.ComputeNumbers(AdditionalParameters.Definitions, model, data, AdditionalParameters.LastWavelength);

    // ---- Build -----------------------------------------------------------------

    public static async Task<ReportBuild> BuildAsync(AnalysisSession s, MapViewModel mapVm, ReportOptions o)
    {
        var build = new ReportBuild();
        var doc = build.Document;
        doc.Title = string.IsNullOrWhiteSpace(o.Title) ? "Analysis Report" : o.Title.Trim();
        doc.Notes = o.Notes?.Trim() ?? string.Empty;
        doc.A4 = o.A4;
        doc.Generated = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        doc.AppVersion = typeof(ReportDataBuilder).Assembly.GetName().Version?.ToString(3) ?? string.Empty;

        // ---- The reported point, evaluated at its values ----
        PointEvaluation? ev;
        EllipsometryData? pointData;
        string? pointLabel = null;
        bool fittedNow = false;
        int point = -1;

        switch (o.Kind)
        {
            case ReportKind.Map:
            {
                var map = s.CurrentMap ?? throw new InvalidOperationException("No map is loaded.");
                point = Math.Clamp(o.PointIndex < 0 ? DefaultMapPoint(map) : o.PointIndex, 0, map.Points.Count - 1);
                var setup = s.MapPointSetup(point) ?? throw new InvalidOperationException("The map point is not available.");
                fittedNow = !setup.Fitted;
                ev = await Task.Run(() => AnalysisSession.EvaluatePoint(setup.Data, setup.Model, setup.UseRange, setup.Fitted ? 0 : 100));
                pointData = setup.Data;
                var p = map.Points[point];
                pointLabel = $"Point {point + 1} of {map.Points.Count} at ({F(p.X)}, {F(p.Y)}) mm";
                doc.KindLabel = map.IsLineScan ? $"Line scan ({map.Points.Count} points)" : $"Map ({map.Points.Count} points)";
                break;
            }

            case ReportKind.Dynamic:
            {
                var times = s.CurrentDynamic?.DynamicTimes ?? throw new InvalidOperationException("No dynamic data is loaded.");
                point = Math.Clamp(o.PointIndex < 0 ? DefaultDynamicPoint(s) : o.PointIndex, 0, times.Length - 1);
                var setup = s.DynamicPointSetup(point) ?? throw new InvalidOperationException("The time point is not available.");
                fittedNow = !setup.Fitted;
                ev = await Task.Run(() => AnalysisSession.EvaluatePoint(setup.Data, setup.Model, setup.UseRange, setup.Fitted ? 0 : 100));
                pointData = setup.Data;
                pointLabel = $"t = {F(times[point])} s (time point {point + 1} of {times.Length})";
                doc.KindLabel = $"Dynamic ({times.Length} time points)";
                break;
            }

            default:
                ev = await s.EvaluateCurrentFitAsync();
                pointData = s.MeasuredData;
                doc.KindLabel = o.Kind == ReportKind.MultiSample
                    ? $"Multi-sample analysis ({ev?.Samples?.Count ?? s.Store.Count} samples)"
                    : "Single measurement";
                break;
        }

        if (ev == null) throw new InvalidOperationException("There is nothing to report: load data and a model first.");
        var model = ev.Model;

        // ---- Summary ----
        string source = s.CurrentMap?.FileName is { Length: > 0 } mf ? mf : s.LastFileName;
        if (!string.IsNullOrWhiteSpace(source)) doc.Summary.Add(("Data", System.IO.Path.GetFileName(source)));
        doc.Summary.Add(("Analysis", doc.KindLabel));
        if (pointLabel != null) doc.Summary.Add(("Reported point", pointLabel));
        doc.Summary.Add(("RMSE", UnitConverter.FormatResultValue(ev.Mse) + (fittedNow ? " (fitted for this report)" : string.Empty)));
        var specData = pointData ?? ev.Samples?.FirstOrDefault(x => x.Data != null)?.Data;
        if (specData != null)
        {
            var angles = specData.SelectedAngles.Count > 0 ? specData.SelectedAngles : specData.AnglesOfIncidence;
            if (angles.Count > 0) doc.Summary.Add(("Angle of incidence", string.Join(", ", angles.Select(a => F(a))) + "°"));
            if (specData.Wavelengths.Length > 0)
                doc.Summary.Add(("Wavelengths", $"{specData.Wavelengths.Length} ({F(specData.Wavelengths.Min())}–{F(specData.Wavelengths.Max())} nm)"));
        }

        if (double.IsFinite(s.VisibleRangeMin) && double.IsFinite(s.VisibleRangeMax) && s.VisibleRangeMax > s.VisibleRangeMin)
            doc.Summary.Add(("Fit range", $"{F(s.VisibleRangeMin)}–{F(s.VisibleRangeMax)} nm"));

        // Fixed parameters that hold an earlier multi-sample analysis's values.
        var msaMatches = o.Kind == ReportKind.MultiSample
            ? new Dictionary<string, MsaProvenance.Match>()
            : MsaProvenance.Find(s.MsaHistory, Optimize.CollectAllParamsForModel(model).Select(kv =>
                new MsaProvenance.Candidate(kv.Key, kv.Value.Ref.Name ?? string.Empty, kv.Value.Ref.Value, kv.Value.Ref.Fit,
                    !string.IsNullOrEmpty(kv.Value.Ref.CoupledTo))));

        // ---- Model ----
        if (o.IncludeModel)
        {
            var sec = new ReportSection("Model")
            {
                Intro = (o.Kind switch
                {
                    ReportKind.Map => "The model at the reported point. ",
                    ReportKind.Dynamic => "The model at the reported time point. ",
                    ReportKind.MultiSample => $"The model of sample {s.Store.ActiveSample?.Label}; values that differ per sample are listed under Fit results. ",
                    _ => string.Empty,
                }) + "Fitted values are shown in red.",
            };
            var stack = new StackBlock { Layers = ModelStackLines.Build(model, UnitSettings.Current.Decimals) };
            stack.Options.AddRange(ModelOptions(model, specData));
            sec.Blocks.Add(stack);
            doc.Sections.Add(sec);
        }

        // ---- Fit results ----
        if (o.IncludeParameters)
        {
            var sec = new ReportSection("Fit results")
            {
                Intro = "Values with 90 % confidence limits (1.65 σ). Limits above a tenth of the value are shown in red.",
            };
            sec.Blocks.Add(ParameterTable(s, ev, model, msaMatches, fittedNow));
            if (DerivedTable(model, pointData ?? s.MeasuredData) is { } derived) sec.Blocks.Add(derived);
            doc.Sections.Add(sec);
        }

        // ---- Measured data and the model fit ----
        if (o.IncludeSpectrum)
        {
            var sec = new ReportSection("Measured data and model fit");
            if (o.Kind == ReportKind.MultiSample && ev.Samples != null)
            {
                foreach (var sample in ev.Samples)
                {
                    var req = await Task.Run(() => SampleFigure(sample, o.Raw));
                    if (req == null) continue;
                    AddPlot(build, sec, req, $"{sample.Label}: measured (color) and model (black)", half: false);
                }
            }
            else if (pointData != null)
            {
                var channel = o.Kind is ReportKind.Map or ReportKind.Dynamic ? RawChannel.PsiDelta : o.Raw;
                var data = pointData;
                var req = await Task.Run(() => SpectrumPlot(data, model, channel));
                string where = pointLabel != null ? $" at the reported point ({pointLabel})" : string.Empty;
                AddPlot(build, sec, req, $"Measured {ChannelText(channel)}{where} (color) and the model (black)", half: false);
            }

            doc.Sections.Add(sec);
        }

        // ---- Optical constants ----
        if (o.IncludeOptical && o.OpticalLayers.Count > 0)
        {
            var sec = new ReportSection("Optical constants");
            var wlSource = specData?.Wavelengths ?? s.MeasuredWavelengths;
            foreach (int li in o.OpticalLayers.Where(i => i >= 0 && i < model.Layers.Count).OrderByDescending(i => i))
            {
                var layer = model.Layers[li];
                var req = await Task.Run(() => OpticalPlot(model, li, wlSource));
                if (req == null) continue;
                AddPlot(build, sec, req, $"{layer.Name} (L{li})", half: true);
            }

            doc.Sections.Add(sec);
        }

        // ---- Across the map / vs time ----
        if (o.Kind == ReportKind.Map && s.CurrentMap is { } m)
            doc.Sections.Add(await MapSection(build, s, mapVm, m, o, point));
        else if (o.Kind == ReportKind.Dynamic && s.CurrentDynamic is { } dyn)
            doc.Sections.Add(await DynamicSection(build, s, dyn, model, o, point));

        // ---- Earlier multi-sample analysis ----
        if (o.IncludeMsa && msaMatches.Count > 0)
            doc.Sections.Add(MsaSection(msaMatches, model));

        return build;
    }

    private static IEnumerable<string> ModelOptions(ModelObject m, EllipsometryData? data)
    {
        if (m.MuellerModeling) yield return "Mueller matrix modeling (4×4)";
        if (m.IsTransmissionEllipsometry) yield return "Transmission ellipsometry";
        else if (m.IncludeBacksideReflection) yield return "Backside reflection";
        if (m.ThicknessNonUniformityEnabled) yield return "Thickness non-uniformity";
        if (m.AngleSpreadEnabled) yield return "Angle spread";
        if (m.IncludeDepolarization) yield return "Depolarization in the fit";
        if (m.DeltaOffsetEnabled) yield return "Delta offsets";
        // the wavelength shift has no switch: listed while it is in use, with the wavelengths it is limited to
        if (m.WavelengthShiftNm is { } shift && (shift.Value != 0.0 || shift.Fit))
            yield return data != null && !m.WavelengthShiftIsForAll(data.Wavelengths.Length)
                ? $"Wavelength shift at {m.WavelengthShiftChoiceText()} nm"
                : "Wavelength shift";
        if (m.LedCorrectionEnabled && data?.LedLineshapes is { Count: > 0 }) yield return "LED bandwidth correction";
    }

    // ---- Tables ------------------------------------------------------------------

    private static TableBlock ParameterTable(AnalysisSession s, PointEvaluation ev, ModelObject model,
        Dictionary<string, MsaProvenance.Match> msa, bool fittedNow)
    {
        var t = new TableBlock { Columns = new[] { "Parameter", "Value", "90 % limit", "Note" } };
        t.Rows.Add(new ReportRow(new[] { "RMSE", UnitConverter.FormatResultValue(ev.Mse), string.Empty,
            fittedNow ? "fitted for this report" : string.Empty }));
        if (ev.PerSampleMse != null)
            foreach (var kv in ev.PerSampleMse)
                t.Rows.Add(new ReportRow(new[] { $"RMSE — {kv.Key}", UnitConverter.FormatResultValue(kv.Value), string.Empty, string.Empty }));

        foreach (var (name, value) in ev.Values)
        {
            double err = ev.Errors.TryGetValue(name, out double e) && double.IsFinite(e) ? e : double.NaN;
            var (toDisplay, unit) = ResultUnits.For(name, model);
            bool poor = double.IsFinite(err) && err > Math.Abs(value) * 0.1;
            t.Rows.Add(new ReportRow(new[]
            {
                s.FriendlyParameterName(name),
                WithUnit(UnitConverter.FormatResultValue(toDisplay(value)), unit),
                double.IsFinite(err) ? "± " + WithUnit(UnitConverter.FormatResultError(toDisplay(err)), unit) : string.Empty,
                poor ? "poorly determined" : string.Empty,
            }, poor ? RowStyle.Poor : RowStyle.Normal));
        }

        if (msa.Count > 0)
        {
            t.Rows.Add(new ReportRow(new[] { "Held fixed at multi-sample analysis values" }, RowStyle.Group));
            foreach (var (key, match) in msa)
            {
                var (toDisplay, unit) = ResultUnits.For(key, model);
                t.Rows.Add(new ReportRow(new[]
                {
                    s.FriendlyParameterName(key),
                    WithUnit(UnitConverter.FormatResultValue(toDisplay(match.Param.Value)), unit),
                    double.IsFinite(match.Param.Error) ? "± " + WithUnit(UnitConverter.FormatResultError(toDisplay(match.Param.Error)), unit) : string.Empty,
                    $"fixed · from MSA {match.Record.Time:yyyy-MM-dd HH:mm} ({match.Record.Samples.Count} samples)",
                }, RowStyle.Msa));
            }

            t.Note = "Rows marked MSA hold the value (and 90 % limit) found by the multi-sample analysis described at the end of this report.";
        }

        return t;
    }

    private static TableBlock? DerivedTable(ModelObject model, EllipsometryData? data)
    {
        var defs = AdditionalParameters.Definitions;
        if (defs.Count == 0) return null;
        var rows = DerivedQuantities.Compute(defs, model, data, AdditionalParameters.LastWavelength);
        if (rows.Count == 0) return null;
        var t = new TableBlock { Caption = "Additional parameters", Columns = new[] { "Parameter", "Value", "Detail" } };
        foreach (var r in rows) t.Rows.Add(new ReportRow(new[] { r.Name, r.Value, r.Detail }, RowStyle.Derived));
        return t;
    }

    private static ReportSection MsaSection(Dictionary<string, MsaProvenance.Match> matches, ModelObject model)
    {
        var sec = new ReportSection("Earlier multi-sample analysis")
        {
            Intro = "The parameters marked MSA in the fit results were held fixed at the values found by fitting several samples together. " +
                    "Highlighted rows are the values used in this analysis.",
        };
        foreach (var rec in matches.Values.Select(m => m.Record).Distinct())
        {
            var used = matches.Values.Where(m => ReferenceEquals(m.Record, rec)).Select(m => m.Param.Key).ToHashSet(StringComparer.Ordinal);
            var t = new TableBlock
            {
                Caption = $"{rec.Time:yyyy-MM-dd HH:mm} — {rec.Samples.Count} samples, RMSE {UnitConverter.FormatResultValue(rec.FitDiff)}",
                Columns = new[] { "Parameter", "Value", "90 % limit", "Note" },
            };
            foreach (var p in rec.Shared)
            {
                var (toDisplay, unit) = ResultUnits.For(p.Key, model);
                bool isUsed = used.Contains(p.Key);
                t.Rows.Add(new ReportRow(new[]
                {
                    p.Display,
                    WithUnit(UnitConverter.FormatResultValue(toDisplay(p.Value)), unit),
                    double.IsFinite(p.Error) ? "± " + WithUnit(UnitConverter.FormatResultError(toDisplay(p.Error)), unit) : string.Empty,
                    isUsed ? "used in this analysis" : "shared by all samples",
                }, isUsed ? RowStyle.Msa : RowStyle.Normal));
            }

            foreach (var p in rec.PerSample)
            {
                var (toDisplay, unit) = ResultUnits.For(p.Key, model);
                t.Rows.Add(new ReportRow(new[]
                {
                    p.Display,
                    WithUnit(UnitConverter.FormatResultValue(toDisplay(p.Value)), unit),
                    double.IsFinite(p.Error) ? "± " + WithUnit(UnitConverter.FormatResultError(toDisplay(p.Error)), unit) : string.Empty,
                    "per sample",
                }));
            }

            t.Note = "Samples: " + string.Join(", ", rec.Samples.Select(l =>
                rec.PerSampleFitDiff.TryGetValue(l, out double f) ? $"{l} (RMSE {UnitConverter.FormatResultValue(f)})" : l));
            sec.Blocks.Add(t);
        }

        return sec;
    }

    // ---- Map -----------------------------------------------------------------------

    private static async Task<ReportSection> MapSection(ReportBuild build, AnalysisSession s, MapViewModel mapVm, MapData map,
        ReportOptions o, int point)
    {
        bool line = map.IsLineScan;
        var sec = new ReportSection(line ? "Across the line scan" : "Across the map")
        {
            Intro = line
                ? "Values along the scan; the reported point is drawn larger."
                : "Interpolated between the measured points (dots); the reported point is ringed. Statistics are over the measured points.",
        };

        var items = new List<(string Quantity, int Wl, string Caption)>();
        if (o.IncludeRawOverview)
        {
            int w = Math.Clamp(o.MapWavelengthIndex, 0, Math.Max(0, map.Wavelengths.Length - 1));
            foreach (var ch in Channels(o.Raw))
            {
                if (ch == "Delta" && !map.HasDelta) continue;
                items.Add((ch, w, $"Measured {mapVm.TitleFor(ch, w)}"));
            }
        }

        foreach (var q in o.Quantities)
            items.Add((q, 0, MapLabel(s, mapVm, q)));

        int id = 0;
        foreach (var (q, w, caption) in items)
        {
            var values = mapVm.ComputeValues(q, w);
            if (values.Length != map.Points.Count || !values.Any(double.IsFinite)) continue;
            var stats = MapStatistics.From(values)?.Rows(compact: false);

            if (line)
            {
                var req = LinePlot(map, values, caption, point);
                AddPlot(build, sec, req, caption, half: true, stats);
                continue;
            }

            var pts = map.Points.Select(p => (p.X, p.Y)).ToList();
            var raster = await Task.Run(() => MapPlot.RenderStatic(map, values,
                new Lazy<MapSurfaceInterpolator>(() => MapSurfaceInterpolator.Build(pts, values), isThreadSafe: true),
                MapFigureSvg.RasterSize, MapFigureSvg.RasterSize));
            string? svg = raster == null ? null : MapFigureSvg.Build(map, raster, point, $"map{++id}");
            sec.Blocks.Add(new FigureBlock { Caption = caption, Svg = svg, Half = true, Stats = stats });
        }

        return sec;
    }

    private static PlotRenderRequest LinePlot(MapData map, double[] values, string yTitle, int point)
    {
        var x = map.LinePositions;
        var order = Enumerable.Range(0, x.Length).OrderBy(i => x[i]).ToArray();
        var req = HalfPlot(map.LineAxisTitle, yTitle);
        req.Legend = false;
        req.Series.Add(new PlotSeries
        {
            X = order.Select(i => x[i]).ToArray(),
            Y = order.Select(i => values[i]).ToArray(),
            Name = "/line",
            Color = Palette[0],
            Thickness = 1.2,
        });
        req.Series.Add(new PlotSeries
        {
            X = (double[])x.Clone(),
            Y = (double[])values.Clone(),
            Name = "/points",
            Color = Palette[0],
            IsScatter = true,
            MarkerSize = 5,
        });
        AddHighlight(req, x, values, point);
        return req;
    }

    // ---- Dynamic -------------------------------------------------------------------

    private static async Task<ReportSection> DynamicSection(ReportBuild build, AnalysisSession s, EllipsometryData full,
        ModelObject pointModel, ReportOptions o, int point)
    {
        var times = full.DynamicTimes!;
        var sec = new ReportSection("Over time")
        {
            Intro = $"The reported time point (t = {F(times[point])} s) is marked.",
        };

        if (o.IncludeRawOverview)
        {
            var wls = o.TimeWavelengths.Where(w => w >= 0 && w < full.Wavelengths.Length).Distinct().Take(MaxTimeWavelengths).ToList();
            foreach (var ch in Channels(o.Raw))
            {
                if (wls.Count == 0) break;
                var req = new PlotRenderRequest { XTitle = "Time [s]", Height = 320, XMarker = (times[point], string.Empty) };
                for (int k = 0; k < wls.Count; k++)
                {
                    int w = wls[k];
                    var y = new double[times.Length];
                    for (int t = 0; t < times.Length; t++) y[t] = ChannelAt(full, ch, t, w);
                    if (!y.Any(double.IsFinite)) continue;
                    req.Series.Add(new PlotSeries
                    {
                        X = times,
                        Y = y,
                        Name = $"{F(full.Wavelengths[w])} nm",
                        Color = Palette[k % Palette.Length],
                        Thickness = 1.6,
                        YAxisLabel = $"{ch} [°]",
                    });
                }

                if (req.Series.Count > 0) AddPlot(build, sec, req, $"Measured {ch} vs time", half: false);
            }
        }

        var res = s.DynamicFitResults;
        var derivedNames = o.Quantities.Where(q => res == null || !res.Series.ContainsKey(q)).ToList();
        var derived = derivedNames.Count > 0 ? await Task.Run(() => DerivedVsTime(s, times.Length)) : new Dictionary<string, (double[] Values, string Unit)>();

        foreach (var q in o.Quantities)
        {
            double[]? y;
            string label;
            if (res != null && res.Series.TryGetValue(q, out var raw))
            {
                var (toDisplay, _) = ResultUnits.For(q, pointModel);
                y = raw.Select(toDisplay).ToArray();
                label = DynamicLabel(s, q);
            }
            else if (derived.TryGetValue(q, out var d))
            {
                y = d.Values;
                label = d.Unit.Length > 0 ? $"{q} [{d.Unit}]" : q;
            }
            else
            {
                continue;
            }

            if (y.Length != times.Length || !y.Any(double.IsFinite)) continue;
            var req = HalfPlot("Time [s]", label);
            req.Legend = false;
            req.Series.Add(new PlotSeries { X = times, Y = y, Name = "/values", Color = Palette[0], IsScatter = true, MarkerSize = 4.5 });
            AddHighlight(req, times, y, point);
            AddPlot(build, sec, req, label, half: true, MapStatistics.From(y)?.Rows(compact: false));
        }

        return sec;
    }

    /// <summary>The Additional Parameters at every time point (each point's values applied to the fit's model copy),
    /// in display units (lengths in the Options thickness unit).</summary>
    private static Dictionary<string, (double[] Values, string Unit)> DerivedVsTime(AnalysisSession s, int n)
    {
        var result = new Dictionary<string, (double[] Values, string Unit)>(StringComparer.Ordinal);
        for (int t = 0; t < n; t++)
        {
            var setup = s.DynamicPointSetup(t);
            if (setup == null) continue;
            foreach (var d in DerivedNumbers(setup.Model, setup.Data))
            {
                if (!result.TryGetValue(d.Name, out var entry))
                {
                    entry = (Enumerable.Repeat(double.NaN, n).ToArray(), DerivedUnit(d.Unit));
                    result[d.Name] = entry;
                }

                entry.Values[t] = d.Unit == "nm" ? UnitConverter.ThicknessToDisplay(d.Value) : d.Value;
            }
        }

        return result;
    }

    /// <summary>Psi or Delta (degrees) of time point <paramref name="t"/> at wavelength index <paramref name="w"/>; from
    /// N, C, S when the series carries no Psi/Delta arrays.</summary>
    private static double ChannelAt(EllipsometryData d, string channel, int t, int w)
    {
        static double At(List<double[]>? list, int t, int w) =>
            list != null && t < list.Count && list[t] is { } a && w < a.Length ? a[w] : double.NaN;

        double v = At(channel == "Psi" ? d.Psi : d.Delta, t, w);
        if (double.IsFinite(v)) return v;

        if (channel == "Psi")
        {
            double n = At(d.N, t, w);
            return double.IsFinite(n) ? 0.5 * Math.Acos(Math.Clamp(n, -1, 1)) * 180 / Math.PI : double.NaN;
        }

        double c = At(d.C, t, w), sn = At(d.S, t, w);
        return double.IsFinite(c) && double.IsFinite(sn) ? DeltaConvention.Canonical(Math.Atan2(sn, c) * 180 / Math.PI) : double.NaN;
    }

    // ---- Per-point text file ------------------------------------------------------------

    /// <summary>Every per-point result of the map or dynamic series (in display units), for the optional text file.</summary>
    public static async Task<PerPointTable?> BuildPerPointAsync(AnalysisSession s, MapViewModel mapVm, ReportKind kind)
    {
        var table = new PerPointTable();
        if (kind == ReportKind.Map && s.CurrentMap is { } map)
        {
            int n = map.Points.Count;
            table.Add("Point", Enumerable.Range(1, n).Select(i => (double)i).ToArray());
            table.Add("X [mm]", map.Points.Select(p => p.X).ToArray());
            table.Add("Y [mm]", map.Points.Select(p => p.Y).ToArray());
            if (map.IsLineScan) table.Add(map.LineAxisTitle, (double[])map.LinePositions.Clone());
            foreach (var (key, _, _) in AvailableQuantities(s, mapVm, ReportKind.Map))
            {
                string unit = mapVm.UnitFor(key);
                table.Add(unit.Length > 0 ? $"{key} [{unit}]" : key, mapVm.ComputeValues(key, 0));
            }

            return table;
        }

        if (kind == ReportKind.Dynamic && s.CurrentDynamic?.DynamicTimes is { } times && s.DynamicFitResults is { } res)
        {
            int n = times.Length;
            table.Add("Point", Enumerable.Range(1, n).Select(i => (double)i).ToArray());
            table.Add("Time [s]", (double[])times.Clone());
            var model = res.FitModel ?? s.Model;
            foreach (var (key, raw) in res.Series)
            {
                if (key == "RMSE") continue;
                var (toDisplay, unit) = ResultUnits.For(key, model);
                table.Add(unit.Length > 0 ? $"{key} [{unit}]" : key, raw.Select(toDisplay).ToArray());
            }

            var derived = await Task.Run(() => DerivedVsTime(s, n));
            foreach (var (name, (values, unit)) in derived)
                if (!res.Series.ContainsKey(name))
                    table.Add(unit.Length > 0 ? $"{name} [{unit}]" : name, values);
            if (res.Series.TryGetValue("RMSE", out var fd)) table.Add("RMSE", fd);
            return table;
        }

        return null;
    }

    // ---- Plots ---------------------------------------------------------------------

    private static void AddPlot(ReportBuild build, ReportSection sec, PlotRenderRequest req, string caption, bool half,
        IReadOnlyList<(string Name, string Value)>? stats = null)
    {
        var fig = new FigureBlock { Caption = caption, Half = half, Stats = stats };
        sec.Blocks.Add(fig);
        build.Plots.Add((fig, req));
    }

    private static PlotRenderRequest HalfPlot(string xTitle, string? yTitle) => new()
    {
        XTitle = xTitle,
        Y1Title = yTitle,
        Width = 360,
        Height = 260,
        TickSize = 10.5,
        TitleSize = 11.5,
        LegendSize = 10,
    };

    private static void AddHighlight(PlotRenderRequest req, double[] x, double[] y, int point)
    {
        if (point < 0 || point >= x.Length || point >= y.Length || !double.IsFinite(y[point])) return;
        req.Series.Add(new PlotSeries
        {
            X = new[] { x[point] },
            Y = new[] { y[point] },
            Name = "/reported",
            Color = ModelColor,
            IsScatter = true,
            MarkerSize = 9,
        });
    }

    private static IEnumerable<string> Channels(RawChannel ch) => ch switch
    {
        RawChannel.Psi => new[] { "Psi" },
        RawChannel.Delta => new[] { "Delta" },
        _ => new[] { "Psi", "Delta" },
    };

    private static string ChannelText(RawChannel ch) => ch switch
    {
        RawChannel.Psi => "Psi",
        RawChannel.Delta => "Delta",
        _ => "Psi and Delta",
    };

    /// <summary>Measured Psi and/or Delta with the model; LED data (few wavelengths) as dots under a smooth model curve.</summary>
    private static PlotRenderRequest SpectrumPlot(EllipsometryData d, ModelObject m, RawChannel channel)
    {
        bool smooth = d.Wavelengths.Length < 25;
        EllipsometryData? gen = null;
        try
        {
            gen = AnalysisSession.ComputeModelCurves(d, m, smooth);
            if (gen == null && smooth)
            {
                smooth = false;
                gen = AnalysisSession.ComputeModelCurves(d, m, false);
            }
        }
        catch
        {
            // The plot still shows the data.
        }

        var req = new PlotRenderRequest { XTitle = UnitConverter.WavelengthAxisTitle, Height = 330 };
        var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
        bool multi = angles.Count > 1;
        bool modelInLegend = false;
        int ai = 0;
        foreach (double angle in angles)
        {
            int idx = d.AnglesOfIncidence.IndexOf(angle);
            if (idx < 0) continue;
            string suffix = multi ? $" {F(angle)}°" : string.Empty;

            void Add(string key, string label, string axis, Color color)
            {
                double[] y;
                try { y = d.GetData(key, idx); }
                catch { return; }
                if (y is not { Length: > 0 }) return;
                req.Series.Add(new PlotSeries
                {
                    X = UnitConverter.WavelengthArrayToDisplay(d.Wavelengths),
                    Y = y,
                    Name = label + suffix,
                    Color = color,
                    Thickness = 1.8,
                    IsScatter = smooth,
                    MarkerSize = 7,
                    YAxisId = axis,
                    YAxisLabel = $"{label} [°]",
                });

                int gi = gen?.AnglesOfIncidence.IndexOf(angle) ?? -1;
                if (gen == null || gi < 0) return;
                double[] gy;
                try { gy = gen.GetData(key, gi); }
                catch { return; }
                req.Series.Add(new PlotSeries
                {
                    X = UnitConverter.WavelengthArrayToDisplay(gen.Wavelengths),
                    Y = gy,
                    Name = modelInLegend ? $"/Model {label}{suffix}" : "Model",
                    Color = ModelColor,
                    Thickness = 1.3,
                    IsDashed = !smooth,
                    YAxisId = axis,
                    YAxisLabel = $"{label} [°]",
                });
                modelInLegend = true;
            }

            Color psiC = ai == 0 ? PsiColor : Palette[(2 * ai) % Palette.Length];
            Color delC = ai == 0 ? DeltaColor : Palette[(2 * ai + 1) % Palette.Length];
            if (channel != RawChannel.Delta) Add("psi", "Psi", "Primary", psiC);
            if (channel != RawChannel.Psi && d.HasDelta)
                Add("delta", "Delta", channel == RawChannel.PsiDelta ? "Secondary" : "Primary", delC);
            ai++;
        }

        return req;
    }

    /// <summary>One multi-sample sample's figure: Psi/Delta for ellipsometry, R or T (p and s when polarized) for intensity data.</summary>
    private static PlotRenderRequest? SampleFigure(SampleEntry sample, RawChannel channel)
    {
        if (sample.Model == null) return null;
        if (sample.DataType == SampleDataType.Ellipsometry)
            return sample.Data == null ? null : SpectrumPlot(sample.Data, sample.Model, channel);

        var d = sample.Intensity;
        if (d == null) return null;
        bool transmission = sample.DataType == SampleDataType.Transmission;
        IntensityData? gen = null;
        try { gen = AnalysisSession.ComputeIntensityModel(d, sample.Model, transmission); }
        catch { /* data only */ }

        var req = new PlotRenderRequest { XTitle = UnitConverter.WavelengthAxisTitle, Height = 300 };
        bool smooth = d.Wavelengths.Length < 25;
        var angles = d.SelectedAngles.Count > 0 ? d.SelectedAngles : d.AnglesOfIncidence;
        bool modelInLegend = false;
        int k = 0;
        foreach (double angle in angles)
        {
            int idx = d.AnglesOfIncidence.IndexOf(angle);
            if (idx < 0) continue;
            string suffix = angles.Count > 1 ? $" {F(angle)}°" : string.Empty;
            var channels = d.IsPolarized
                ? new[] { (d.Values, d.ChannelPLabel, gen?.Values), (d.SValues, d.ChannelSLabel, gen?.SValues) }
                : new[] { (d.Values, d.DisplayChannel, gen?.Values) };
            foreach (var (meas, label, model) in channels)
            {
                if (idx >= meas.Count || meas[idx] is not { Length: > 0 } y) continue;
                req.Series.Add(new PlotSeries
                {
                    X = UnitConverter.WavelengthArrayToDisplay(d.Wavelengths),
                    Y = y,
                    Name = label + suffix,
                    Color = Palette[k++ % Palette.Length],
                    Thickness = 1.8,
                    IsScatter = smooth,
                    MarkerSize = 7,
                    YAxisLabel = d.DisplayChannel,
                });
                if (model != null && idx < model.Count && model[idx] is { Length: > 0 } gy)
                {
                    req.Series.Add(new PlotSeries
                    {
                        X = UnitConverter.WavelengthArrayToDisplay(d.Wavelengths),
                        Y = gy,
                        Name = modelInLegend ? $"/Model {label}{suffix}" : "Model",
                        Color = ModelColor,
                        Thickness = 1.3,
                        IsDashed = true,
                        YAxisLabel = d.DisplayChannel,
                    });
                    modelInLegend = true;
                }
            }
        }

        return req.Series.Count > 0 ? req : null;
    }

    /// <summary>n and k (or e1 and e2, per the Options) of one layer, every arm for an anisotropic layer.</summary>
    private static PlotRenderRequest? OpticalPlot(ModelObject model, int li, double[]? measuredWl)
    {
        try
        {
            var wl = AnalysisSession.OpticalGrid(measuredWl ?? Array.Empty<double>());
            var (n, k, nz, kz) = AnalysisSession.ComputeLayerOptical(model, li, wl);
            var x = UnitConverter.WavelengthArrayToDisplay(wl);
            string pl = UnitConverter.PrimaryOpticalLabel, sl = UnitConverter.SecondaryOpticalLabel;
            var req = HalfPlot(UnitConverter.WavelengthAxisTitle, null);

            void Add(double[] a, double[] b, string suffix, bool dashed, double thickness = 1.8)
            {
                var (p, q) = UnitConverter.OpticalToDisplay(a, b);
                req.Series.Add(new PlotSeries { X = x, Y = p, Name = pl + suffix, Color = NColor, Thickness = thickness, IsDashed = dashed, YAxisId = "Primary", YAxisLabel = pl });
                req.Series.Add(new PlotSeries { X = x, Y = q, Name = sl + suffix, Color = KColor, Thickness = thickness, IsDashed = dashed, YAxisId = "Secondary", YAxisLabel = sl });
            }

            // a biaxial layer: X solid, Y thin dashes, Z dashes
            var y = AnalysisSession.ComputeLayerOpticalY(model, li, wl);
            Add(n, k, nz == null ? string.Empty : y != null ? " (X)" : " (XY)", false);
            if (y is { } ny) Add(ny.N, ny.K, " (Y)", true, 1.1);
            if (nz != null && kz != null) Add(nz, kz, " (Z)", true);
            return req.Series.Any(sr => sr.Y.Any(double.IsFinite)) ? req : null;
        }
        catch
        {
            return null;
        }
    }

    private static string WithUnit(string value, string unit) => unit.Length > 0 ? $"{value} {unit}" : value;

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
