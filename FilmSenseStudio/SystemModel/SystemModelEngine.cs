#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FilmSenseStudio.SystemModel;

/// <summary>
/// Computes and fits the Gen4 System Model for a <see cref="SystemModelState"/>:
/// <list type="bullet">
/// <item><see cref="FitJoint"/>: one fit over all included LEDs; system parameters vary per LED, share one value, or
/// follow a λ series, and beam-splitter chip parameters (layer thicknesses, materials) take part, with couplings
/// between chips resolved on every evaluation.</item>
/// <item><see cref="FitFs1Sequence"/>: FS-1's own procedure, LED by LED in two stages from FS-1's starting values
/// (FS-1.cpp FitSTCal), for reproducing the instrument's results.</item>
/// <item><see cref="FitAllRecords"/>: either fit for every record of a time series.</item>
/// </list>
/// All fits use <see cref="Fs1Lmmin"/>, the instrument's own least-squares engine.
/// </summary>
public sealed class SystemModelEngine
{
    private readonly SystemModelState _s;
    private BeamSplitterOptics[] _optics = Array.Empty<BeamSplitterOptics>();

    public SystemModelEngine(SystemModelState state)
    {
        _s = state;
        RebuildOptics();
    }

    /// <summary>Rebuilds the beam-splitter optics (after a chip's structure, form or LED averaging changed).</summary>
    public void RebuildOptics()
    {
        Optimize.ApplyCouplingsAcrossSamples(_s.BeamSplitters.Select(c => c.Model).ToList());
        _optics = _s.BeamSplitters.Select(c => new BeamSplitterOptics(c, _s.Data.Wavelengths, _s.Data.Lineshapes)).ToArray();
    }

    /// <summary>The model matrix of one LED (16 values, row-major, normalized to [0,0]).</summary>
    public double[] LedMatrix(int led)
    {
        var m = new double[16];
        LedMatrix(led, m, 0);
        return m;
    }

    private void LedMatrix(int led, double[] output, int offset)
    {
        var v = Gen4Model.Values(_s.Parameters, led, _s.Data.Wavelengths[led]);
        Gen4Model.Matrix(v, (bs, aoi) =>
        {
            _optics[bs].Evaluate(led, aoi, out var r, out var t);
            return (r, t);
        }, output, offset);
    }

    /// <summary>Beam splitter <paramref name="bs"/>'s reflection and transmission at each LED, at that LED's
    /// tilt-corrected angle of incidence.</summary>
    public (double Aoi, PassMueller R, PassMueller T)[] BeamSplitterAtLeds(int bs)
    {
        var optics = _optics;
        var result = new (double, PassMueller, PassMueller)[_s.LedCount];
        if (bs < 0 || bs >= optics.Length) return result;
        for (int i = 0; i < result.Length; i++)
        {
            var v = Gen4Model.Values(_s.Parameters, i, _s.Data.Wavelengths[i]);
            Gen4Model.Misalign(v.RotP[bs], v.Aoi[bs], v.TiltX, v.TiltY, out double aoi, out _);
            optics[bs].Evaluate(i, aoi, out var r, out var t);
            result[i] = (aoi, r, t);
        }
        return result;
    }

    /// <summary>Fit Diff of one LED for the current parameters (FS-1 definition, 16 elements).</summary>
    public double LedFitDiff(int led)
    {
        var model = LedMatrix(led);
        var meas = _s.MeasuredVector(new[] { led });
        double ss = 0;
        for (int i = 0; i < 16; i++) ss += (meas[i] - model[i]) * (meas[i] - model[i]);
        return Math.Sqrt(ss / 16);
    }

    // ---- Joint fit -------------------------------------------------------------------------------------

    private sealed class Var
    {
        public string Key = "", Name = "";
        public Parameter P = null!;
        public int Led = -1;    // LED it affects, -1 = all
        public int Chip = -1;   // beam-splitter chip it belongs to, -1 = system
    }

    /// <summary>The free parameters of the current setup (what a joint fit varies), in display order.</summary>
    private List<Var> CollectVariables(int[] leds)
    {
        var vars = new List<Var>();
        var wl = _s.Data.Wavelengths;
        foreach (var sp in _s.Parameters.All)
        {
            switch (sp.Mode)
            {
                case SpectralMode.PerLed:
                    foreach (int led in leds)
                        if (sp.PerLed[led].Fit)
                            vars.Add(new Var { Key = $"{sp.Key}@{led}", Name = $"{sp.Label} @ {wl[led]:0} nm", P = sp.PerLed[led], Led = led });
                    break;
                case SpectralMode.Shared:
                    if (sp.Shared.Fit) vars.Add(new Var { Key = sp.Key, Name = sp.Label, P = sp.Shared });
                    break;
                default:
                    for (int k = 0; k <= Math.Min(sp.Order, sp.Coeffs.Count - 1); k++)
                        if (sp.Coeffs[k].Fit)
                            vars.Add(new Var { Key = $"{sp.Key}.c{k}", Name = $"{sp.Label} c{k}", P = sp.Coeffs[k] });
                    break;
            }
        }
        for (int c = 0; c < _s.BeamSplitters.Count; c++)
        {
            var chip = _s.BeamSplitters[c];
            foreach (var (key, fp) in Optimize.CollectAllParamsForModel(chip.Model))
            {
                if (!fp.Ref.Fit || !string.IsNullOrEmpty(fp.Ref.CoupledTo)) continue;
                if (fp.LayerIndex < 0 && key != "BacksidePct") continue;   // ellipsometry-only model options
                string layer = fp.LayerIndex >= 0 && fp.LayerIndex < chip.Model.Layers.Count ? chip.Model.Layers[fp.LayerIndex].Name
                    : key.Contains(".Backside") ? "backside" : "";
                vars.Add(new Var { Key = $"{chip.Name}.{key}", Name = $"{chip.Name}: {layer} {fp.Ref.Name}".Replace("  ", " "), P = fp.Ref, Chip = c });
            }
        }
        return vars;
    }

    private static Fs1Lmmin.Variable ToFitVariable(Var v, bool systemUnbounded) => new()
    {
        Name = v.Name,
        Get = () => v.P.Value,
        Set = x => v.P.SetValueSilently(x),
        Min = v.Chip < 0 && systemUnbounded ? 0 : v.P.Min,
        Max = v.Chip < 0 && systemUnbounded ? 0 : v.P.Max,
        GridStep = v.P.Increment > 0 ? v.P.Increment : -1,
    };

    /// <summary>One fit over all included LEDs with the current modes, fit flags and chip setups.</summary>
    public SystemFitResult FitJoint(CancellationToken ct = default)
    {
        int[] leds = _s.FitLeds;
        if (leds.Length == 0) throw new InvalidOperationException("No LEDs are included in the fit.");
        RebuildOptics();
        var vars = CollectVariables(leds);
        var data = _s.MeasuredVector(leds);
        bool couplings = _s.BeamSplitters.Any(c => Optimize.CollectAllParamsForModel(c.Model).Values.Any(fp => !string.IsNullOrEmpty(fp.Ref.CoupledTo)));
        var chipModels = _s.BeamSplitters.Select(c => c.Model).ToList();

        // Evaluate only what changed: a per-LED variable affects its own LED's 16 values; shared, series and chip
        // variables affect all LEDs (and chip variables need the chip optics re-evaluated).
        var last = new double[vars.Count];
        var cache = new double[16 * leds.Length];
        bool first = true;
        var ledSlot = new Dictionary<int, int>();
        for (int k = 0; k < leds.Length; k++) ledSlot[leds[k]] = k;

        void Model(double[] calc)
        {
            var dirtyLeds = new HashSet<int>();
            bool all = first, chipsChanged = first;
            for (int i = 0; i < vars.Count; i++)
            {
                double v = vars[i].P.Value;
                if (!first && v == last[i]) continue;
                last[i] = v;
                if (vars[i].Chip >= 0) chipsChanged = true;
                if (vars[i].Led < 0) all = true;
                else dirtyLeds.Add(vars[i].Led);
            }
            if (chipsChanged)
            {
                if (couplings) Optimize.ApplyCouplingsAcrossSamples(chipModels);
                if (vars.Any(v => v.Chip >= 0) || couplings)
                    foreach (var o in _optics) o.Refresh();
            }
            if (chipsChanged) all = true;
            first = false;
            for (int k = 0; k < leds.Length; k++)
                if (all || dirtyLeds.Contains(leds[k])) LedMatrix(leds[k], cache, 16 * k);
            Array.Copy(cache, calc, calc.Length);
        }

        var fvars = vars.Select(v => ToFitVariable(v, systemUnbounded: false)).ToList();
        Fs1Lmmin.Result res;
        if (fvars.Count == 0)
        {
            var calc = new double[data.Length];
            Model(calc);
            double ss = 0;
            for (int i = 0; i < data.Length; i++) ss += (data[i] - calc[i]) * (data[i] - calc[i]);
            res = new Fs1Lmmin.Result { FitDiff = Math.Sqrt(ss / data.Length) };
        }
        else
        {
            res = Fs1Lmmin.Fit(fvars, Model, data, null, calcErrors: true, ct);
        }
        if (couplings) Optimize.ApplyCouplingsAcrossSamples(chipModels);
        foreach (var o in _optics) o.Refresh();

        var ledFd = Enumerable.Repeat(double.NaN, _s.LedCount).ToArray();
        foreach (int led in leds) ledFd[led] = LedFitDiff(led);
        return new SystemFitResult
        {
            Method = "Joint fit",
            FitDiff = res.FitDiff,
            LedFitDiff = ledFd,
            Cancelled = res.Cancelled,
            Correlation = res.Correlation,
            Values = vars.Select((v, i) => new SystemFitValue(v.Key, v.Name, v.P.Value,
                res.Errors != null ? res.Errors[i] : double.NaN, v.Led)).ToList(),
        };
    }

    // ---- FS-1 fit sequence -----------------------------------------------------------------------------

    /// <summary>
    /// FS-1's per-LED optical-elements fit (FS-1.cpp FitSTCal): every system parameter is set per LED; for each
    /// included LED the FS-1 starting values are set (RetComp 90, RotComp −45, gains 1, azimuths 0/−45/45/0, angles
    /// 38/45/45/57, lens 0), then stage 1 fits RotDet, RotComp, RetComp and stage 2 adds RotP2, RotP3, the four
    /// angles, gains 2-4 and the lens terms. RotDet is never reset: each LED starts from the previous LED's result and
    /// the first from <paramref name="rotDetStart"/> (the previous calibration's last value on the instrument).
    /// Beam-splitter chip parameters stay fixed, as in FS-1.
    /// </summary>
    /// <summary>
    /// The setup <see cref="FitFs1Sequence"/> imposes - every parameter per LED with FS-1's fit flags - done ahead on the
    /// caller's (UI) thread: those setters notify the bound editors, and they only notify on a change, so the
    /// sequence's own calls on the fit thread are then silent.
    /// </summary>
    public void PrepareFs1Sequence()
    {
        foreach (var sp in _s.Parameters.All)
        {
            sp.SetMode(SpectralMode.PerLed, _s.Data.Wavelengths);
            foreach (int m in _s.FitLeds) sp.PerLed[m].Fit = sp.DefaultFit;
        }
    }

    public SystemFitResult FitFs1Sequence(double rotDetStart, CancellationToken ct = default)
    {
        int[] leds = _s.FitLeds;
        if (leds.Length == 0) throw new InvalidOperationException("No LEDs are included in the fit.");
        RebuildOptics();
        var p = _s.Parameters;
        var wl = _s.Data.Wavelengths;
        foreach (var sp in p.All) sp.SetMode(SpectralMode.PerLed, wl);

        var values = new List<SystemFitValue>();
        var ledFd = Enumerable.Repeat(double.NaN, _s.LedCount).ToArray();
        double rotDet = rotDetStart;
        double ssAll = 0;
        bool cancelled = false;
        foreach (int m in leds)
        {
            foreach (var sp in p.All) { sp.PerLed[m].SetValueSilently(sp.Default); sp.PerLed[m].Fit = sp.DefaultFit; }
            p.RotDet.PerLed[m].SetValueSilently(rotDet);

            var data = _s.MeasuredVector(new[] { m });
            void Model(double[] calc) => LedMatrix(m, calc, 0);
            Fs1Lmmin.Variable V(SpectralParameter sp) => ToFitVariable(
                new Var { Name = $"{sp.Label} @ {wl[m]:0} nm", P = sp.PerLed[m], Led = m }, systemUnbounded: true);

            var stage1 = new List<Fs1Lmmin.Variable> { V(p.RotDet), V(p.RotComp), V(p.RetComp) };
            var r1 = Fs1Lmmin.Fit(stage1, Model, data, null, calcErrors: false, ct);
            if (r1.Cancelled) { cancelled = true; break; }

            var stage2Params = new List<SpectralParameter> { p.RotDet, p.RotComp, p.RetComp, p.BsRotation[1], p.BsRotation[2],
                p.BsAoi[0], p.BsAoi[1], p.BsAoi[2], p.BsAoi[3], p.Gains[1], p.Gains[2], p.Gains[3], p.Cw, p.Sw };
            var stage2 = stage2Params.Select(V).ToList();
            var r2 = Fs1Lmmin.Fit(stage2, Model, data, null, calcErrors: true, ct);
            if (r2.Cancelled) { cancelled = true; break; }

            ledFd[m] = r2.FitDiff;
            ssAll += r2.FitDiff * r2.FitDiff * 16;
            for (int i = 0; i < stage2Params.Count; i++)
            {
                var sp = stage2Params[i];
                values.Add(new SystemFitValue($"{sp.Key}@{m}", $"{sp.Label} @ {wl[m]:0} nm", sp.PerLed[m].Value,
                    r2.Errors != null ? r2.Errors[i] : double.NaN, m));
            }
            rotDet = p.RotDet.PerLed[m].Value;
        }

        var order = new List<string> { "RotDet", "RotComp", "RetComp", "RotP2", "RotP3", "AOI1", "AOI2", "AOI3", "AOI4", "D2", "D3", "D4", "Cw", "Sw" };
        int fitted = ledFd.Count(d => !double.IsNaN(d));
        return new SystemFitResult
        {
            Method = "FS-1 fit sequence",
            FitDiff = fitted > 0 ? Math.Sqrt(ssAll / (16.0 * fitted)) : double.NaN,
            LedFitDiff = ledFd,
            Cancelled = cancelled,
            Values = values.OrderBy(v => order.IndexOf(v.Key.Split('@')[0])).ThenBy(v => v.Led).ToList(),
        };
    }

    /// <summary>Every system and chip parameter under the keys the fits report (Key@led, Key, Key.ck, BSn.key).</summary>
    public Dictionary<string, Parameter> KeyedParameters()
    {
        var d = new Dictionary<string, Parameter>();
        foreach (var sp in _s.Parameters.All)
        {
            for (int i = 0; i < sp.PerLed.Count; i++) d[$"{sp.Key}@{i}"] = sp.PerLed[i];
            d[sp.Key] = sp.Shared;
            for (int k = 0; k < sp.Coeffs.Count; k++) d[$"{sp.Key}.c{k}"] = sp.Coeffs[k];
        }
        foreach (var chip in _s.BeamSplitters)
            foreach (var (key, fp) in Optimize.CollectAllParamsForModel(chip.Model)) d[$"{chip.Name}.{key}"] = fp.Ref;
        return d;
    }

    /// <summary>Sets the parameters to record <paramref name="r"/>'s values from a Fit-all-records result (values
    /// whose key is not in the current setup, or that were not fitted for that record, are skipped).</summary>
    public void ApplyBatchRecord(SystemBatchResult batch, int r)
    {
        var keyed = KeyedParameters();
        foreach (var (key, values) in batch.Series)
            if (r >= 0 && r < values.Length && double.IsFinite(values[r]) && keyed.TryGetValue(key, out var p))
                p.SetValueSilently(values[r]);
    }

    /// <summary>The previous calibration's last RotDet as logged (FS-1 starts the first LED from it), or 0.</summary>
    public double LoggedRotDetStart()
    {
        int r = _s.RecordIndex;
        if (r <= 0) return 0;
        var prev = _s.Data.Records[r - 1].Fs1;
        double v = prev.Length > 0 && prev[^1] != null ? prev[^1]!.RotDet : double.NaN;
        return double.IsFinite(v) ? v : 0;
    }

    // ---- Every record -----------------------------------------------------------------------------------

    /// <summary>
    /// Fits every record in turn. The joint fit starts each record from the previous record's result; the FS-1
    /// sequence carries RotDet over from record to record as the instrument does. Leaves the last record selected
    /// with its fitted values.
    /// </summary>
    public SystemBatchResult FitAllRecords(bool fs1Sequence, IProgress<int>? progress, CancellationToken ct = default)
    {
        int n = _s.Data.Records.Count;
        var time = new double[n];
        var temp = new double[n];
        var src = new double[n];
        var fd = Enumerable.Repeat(double.NaN, n).ToArray();
        var series = new Dictionary<string, double[]>();
        var names = new Dictionary<string, string>();
        double rotDet = 0;
        int done = 0;
        for (int r = 0; r < n && !ct.IsCancellationRequested; r++)
        {
            _s.RecordIndex = r;
            var rec = _s.Record;
            time[r] = rec.TimeHours; temp[r] = rec.Temperature; src[r] = rec.SourceTemperature;
            var res = fs1Sequence ? FitFs1Sequence(rotDet, ct) : FitJoint(ct);
            if (res.Cancelled) break;
            fd[r] = res.FitDiff;
            foreach (var v in res.Values)
            {
                if (!series.TryGetValue(v.Key, out var arr)) series[v.Key] = arr = Enumerable.Repeat(double.NaN, n).ToArray();
                arr[r] = v.Value;
            }
            for (int led = 0; led < res.LedFitDiff.Length; led++)
            {
                string key = $"FitDiff@{led}";
                if (double.IsNaN(res.LedFitDiff[led])) continue;
                if (!series.TryGetValue(key, out var arr)) series[key] = arr = Enumerable.Repeat(double.NaN, n).ToArray();
                arr[r] = res.LedFitDiff[led];
            }
            if (fs1Sequence)
            {
                int lastLed = _s.FitLeds.LastOrDefault();
                rotDet = _s.Parameters.RotDet.PerLed[lastLed].Value;
            }
            done = r + 1;
            progress?.Report(done);
        }

        return new SystemBatchResult
        {
            Method = fs1Sequence ? "FS-1 fit sequence" : "Joint fit",
            TimeHours = time,
            Temperature = temp,
            SourceTemperature = src,
            FitDiff = fd,
            Series = series,
            Fs1Series = LoggedSeries(),
            Completed = done,
        };
    }

    /// <summary>FS-1's logged per-LED results for every record, under the same keys as the fitted values.</summary>
    public Dictionary<string, double[]> LoggedSeries()
    {
        var recs = _s.Data.Records;
        int n = recs.Count, nLed = _s.LedCount;
        var d = new Dictionary<string, double[]>();
        void Put(string key, int r, double v)
        {
            if (!d.TryGetValue(key, out var a)) d[key] = a = Enumerable.Repeat(double.NaN, n).ToArray();
            a[r] = v;
        }
        for (int r = 0; r < n; r++)
            for (int m = 0; m < nLed && m < recs[r].Fs1.Length; m++)
            {
                var f = recs[r].Fs1[m];
                if (f == null) continue;
                Put($"RotDet@{m}", r, f.RotDet);
                Put($"RetComp@{m}", r, f.RetComp);
                Put($"RotComp@{m}", r, f.RotComp);
                Put($"RotP2@{m}", r, f.RotP2);
                Put($"RotP3@{m}", r, f.RotP3);
                for (int k = 0; k < 4; k++) Put($"AOI{k + 1}@{m}", r, f.BsAoi[k]);
                for (int k = 0; k < 3; k++) Put($"D{k + 2}@{m}", r, f.Gains[k]);
                Put($"Cw@{m}", r, f.Cw);
                Put($"Sw@{m}", r, f.Sw);
                Put($"FitDiff@{m}", r, f.OpticsFitDiff);
            }
        return d;
    }
}
