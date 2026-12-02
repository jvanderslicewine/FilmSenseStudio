#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Model.Elements;

/// <summary>The outcome of an element fit (<see cref="ElementFitter.Fit"/>).</summary>
public sealed class ElementFitResult
{
    public bool Succeeded { get; init; }
    public string Message { get; init; } = "";

    /// <summary>rms of measured − model over the fitted elements (raw; FS Studio shows it ×1000).</summary>
    public double Rmse { get; init; } = double.NaN;

    /// <summary>Per LED, the rms of its elements (NaN where the LED wasn't used).</summary>
    public double[] LedRms { get; init; } = Array.Empty<double>();

    public int Points { get; init; }
    public int Parameters { get; init; }
    public int Iterations { get; init; }

    /// <summary>The fitted parameters, as the Results panel lists them.</summary>
    public List<(string Name, double Value)> Values { get; init; } = new();

    /// <summary>90 % confidence limits (1.645 σ), by result name.</summary>
    public Dictionary<string, double> Errors90 { get; init; } = new();

    /// <summary>The grid searches (e.g. a fringe term's Peaks): per searched parameter (by result name) the rms reached at each
    /// grid value with everything else fitted there, so the aliases (other Peaks that nearly fit) can be seen.</summary>
    public List<ElementSearch> Searches { get; init; } = new();
}

/// <summary>One grid search: the rms (raw) at each value of the searched parameter.</summary>
public sealed record ElementSearch(string Name, double[] Values, double[] Rms);

/// <summary>A term's values at every LED from the measured matrix (each LED fitted on its own), for the plots.</summary>
public sealed class ElementLedValues
{
    public double[] Wavelengths { get; init; } = Array.Empty<double>();

    /// <summary>By term key: the value at each LED (NaN where it couldn't be fitted).</summary>
    public Dictionary<string, double[]> Values { get; init; } = new();

    /// <summary>By term key: the 1 σ error at each LED.</summary>
    public Dictionary<string, double[]> Errors { get; init; } = new();

    /// <summary>Per LED: the retardation (nm), δ·λ/360° (<see cref="ElementModel.Retardance"/>: NaN for a polarizer concept
    /// without one retarder), and the matrix's diattenuation |D| (not the extinction ratio: the plot converts it).</summary>
    public double[] Retardation { get; init; } = Array.Empty<double>();
    public double[] Diattenuation { get; init; } = Array.Empty<double>();

    /// <summary>Per LED: the depolarization index of the matrix itself, √((Σ mᵢⱼ² − 1)/3) normalized to m11 (1 = non-depolarizing,
    /// Σ mᵢⱼ² = 4); NaN where the LED wasn't solved for all 16 elements.</summary>
    public double[] DepolarizationIndex { get; init; } = Array.Empty<double>();

    /// <summary>The LED-averaged model only (<see cref="ElementFitter.Convolved"/>): the band-averaged matrix at each wavelength
    /// (normalized), what the Mueller views draw as the model; null for measured values.</summary>
    public double[][,] Matrices { get; init; }
}

/// <summary>
/// Fits an <see cref="ElementModel"/> to a Mueller matrix measurement: unweighted least squares of every measured element but
/// m11 (normalized to M11) against the model's as the measurement's solve returns them (at an LED solved for 12 elements, the
/// model's fourth column folded in, <see cref="MuellerData.FoldedElement"/>; at one solved for 16, all 15), with the model at
/// each LED averaged over the LED's band when <see cref="ElementModel.LedBandwidth"/> is on. Levenberg–Marquardt, a numerical
/// Jacobian, bounds by clamping, except an angle, a phase or a polarizer's face retardance whose bounds span a whole period
/// (the defaults): it runs free and is put back inside them after the fit (<see cref="Tidy"/>); a fringe term's amplitude and
/// phase are fitted as the linear pair (A·cosφ, A·sinφ) where their bounds allow it; every fitted parameter with a grid step
/// (<see cref="Parameter.Increment"/>, e.g. a fringe term's Peaks) is searched over its range first, the others fitted at each
/// step, and the fit finished from the search's few best minima (aliasing: fringes faster than the LED spacing fit the LEDs at
/// many Peaks; the bandwidth average and the other LEDs pick one, not always at the best grid point).
/// </summary>
public static class ElementFitter
{
    public const double Z90 = 1.6448536269514722;

    /// <summary>The most steps one grid search takes (a finer step over its range is widened to fit).</summary>
    public const int MaxGridSteps = 401;

    /// <summary>How many of a grid search's deepest local minima the final fit starts from (the lowest result is kept).</summary>
    public const int SearchStarts = 4;

    // ---- the model at the LEDs -------------------------------------------------------------------------------------

    /// <summary>The sub-wavelengths and weights of LED <paramref name="led"/>'s band, fine enough for the model's fastest
    /// variation (fringes, or a large retardation; with <paramref name="forSearch"/>, the default, also the largest Peaks a
    /// fit's search may reach, so the fit, its reported rms and the views average the same nodes); its peak alone without a
    /// lineshape or with the bandwidth off.</summary>
    public static (double[] W, double[] Wt) Nodes(ElementModel model, MuellerData data, int led, bool forSearch = true)
    {
        double peak = data.Wavelengths[led];
        var shape = data.LedLineshapes != null && led < data.LedLineshapes.Length ? data.LedLineshapes[led] : null;
        shape ??= DefaultLineshape(peak);
        if (!model.LedBandwidth || shape == null || !(shape.W > 0)) return (new[] { peak }, new[] { 1.0 });
        var (w, wt) = shape.GenerateQuadrature(LedQuadratureDensity.HighAccuracy);
        if (w.Length < 2) return (w, wt);
        // nodes at least 10 per period of the fastest variation (in a fit, of the largest Peaks its search may reach)
        double need = FastestPeriod(model, peak, forSearch) / 10;
        double step = (w[^1] - w[0]) / (w.Length - 1);
        if (!(need > 0) || step <= need) return (w, wt);
        int n = Math.Min(4001, (int)Math.Ceiling((w[^1] - w[0]) / need) + 1);
        var x = new double[n];
        var y = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            x[i] = w[0] + (w[^1] - w[0]) * i / (n - 1);
            y[i] = Math.Max(0, shape.Evaluate(x[i]));
            sum += y[i];
        }
        if (sum > 0) for (int i = 0; i < n; i++) y[i] /= sum;
        return (x, y);
    }

    /// <summary>For data saved without lineshapes (straight-through runs saved by older FS Studio builds carry none; newer runs
    /// of both geometries carry the instrument's): the factory lineshape of the FS-8 LED nearest <paramref name="peak"/>
    /// (within 25 nm), moved to that peak; null if none is near.</summary>
    public static LedLineshape DefaultLineshape(double peak)
    {
        var best = FsLedDefaults.Fs8Table.OrderBy(s => Math.Abs(s.P - peak)).FirstOrDefault();
        if (best == null || Math.Abs(best.P - peak) > 25) return null;
        var s = FsLedDefaults.Clone(best);
        s.P = peak;
        return s;
    }

    /// <summary>The shortest period (nm) in wavelength near <paramref name="lambdaNm"/> of the model's terms: a fringe term's
    /// (with <paramref name="forSearch"/>, the largest Peaks its search may reach), a retardance's (360° of it); +∞ when
    /// nothing oscillates.</summary>
    public static double FastestPeriod(ElementModel model, double lambdaNm, bool forSearch = true)
    {
        double best = double.PositiveInfinity;
        double span = model.FringeSpan;
        foreach (var t in model.ActiveTerms)
        {
            if (t.Mode == TermMode.Fringes)
            {
                double peaks = model.PeaksFor(t);
                var src = model.PeaksFollow(t)?.Peaks ?? t.Peaks;
                if (forSearch && src.Fit && src.Increment > 0 && src.Max > src.Min) peaks = Math.Max(peaks, src.Max);
                if (peaks > 0 && span > 0) best = Math.Min(best, lambdaNm * lambdaNm * span / peaks);
            }
            if (t.IsRetardance)
            {
                double r = Math.Abs(t.Value(lambdaNm, -1, model)) * lambdaNm / 360.0;   // retardation, nm
                if (r > 1) best = Math.Min(best, lambdaNm * lambdaNm / r);
            }
        }
        return best;
    }

    /// <summary>The model at LED <paramref name="led"/>, averaged over its band, normalized.</summary>
    public static double[,] LedMatrix(ElementModel model, MuellerData data, int led) => LedMatrix(model, led, Nodes(model, data, led));

    private static double[,] LedMatrix(ElementModel model, int led, (double[] W, double[] Wt) nodes)
    {
        var (w, wt) = nodes;
        if (w.Length == 1) return model.Matrix(w[0], led);
        var sum = new double[4, 4];
        for (int q = 0; q < w.Length; q++)
        {
            if (wt[q] == 0) continue;
            var m = model.Matrix(w[q], led);
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) sum[i, j] += wt[q] * m[i, j];
        }
        return ElementMath.Normalized(sum);
    }

    /// <summary>The model's matrices at every LED of the data (band-averaged); null entries where an LED has no wavelength.</summary>
    public static double[][,] LedMatrices(ElementModel model, MuellerData data) =>
        Enumerable.Range(0, data.Wavelengths.Length).Select(k => double.IsFinite(data.Wavelengths[k]) ? LedMatrix(model, data, k) : null).ToArray();

    /// <summary>The LEDs a fit uses: a finite solved matrix and (for a 12-element LED) a known fold-in.</summary>
    public static int[] UsableLeds(MuellerData data)
    {
        var list = new List<int>();
        for (int k = 0; k < data.Matrix.Length && k < data.Wavelengths.Length; k++)
        {
            var m = data.Matrix[k];
            if (m == null || !double.IsFinite(data.Wavelengths[k])) continue;
            bool ok = true;
            for (int i = 0; i < 4 && ok; i++) for (int j = 0; j < m.GetLength(1) && ok; j++) ok = double.IsFinite(m[i, j]);
            if (!ok || !(m[0, 0] != 0)) continue;
            var f = data.FoldInOf(k);
            if (data.MeasuredColumns(k) < MuellerData.AllColumns && !(double.IsFinite(f[0]) && double.IsFinite(f[1]) && double.IsFinite(f[2]))) continue;
            list.Add(k);
        }
        return list.ToArray();
    }

    private static readonly double[] NoFold = new double[3];

    /// <summary>LED <paramref name="k"/>'s fold-in as the fit applies it: none where all 16 elements were solved (the fourth
    /// column is measured there, whatever a re-solve of the positions gives), as PolarizerFit and WaveplateFit apply it.</summary>
    private static double[] FoldInFor(MuellerData data, int k) =>
        data.MeasuredColumns(k) == MuellerData.AllColumns ? NoFold : data.FoldInOf(k);

    /// <summary>The model's element as the measurement shows it at LED <paramref name="k"/> (fold-in for a 12-element LED).</summary>
    public static double Folded(double[,] m, double[] f, int row, int col)
    {
        if (col >= MuellerData.Columns) return m[row, col];
        double m11 = m[0, 0] + m[0, 3] * f[0];
        return (m[row, col] + m[row, 3] * f[col]) / m11;
    }

    /// <summary>rms of measured − model over every usable LED's measured elements but m11, and per LED.</summary>
    public static double Rms(ElementModel model, MuellerData data, out double[] perLed)
    {
        var leds = UsableLeds(data);
        perLed = Enumerable.Repeat(double.NaN, data.Wavelengths.Length).ToArray();
        double ss = 0;
        int n = 0;
        foreach (int k in leds)
        {
            var m = LedMatrix(model, data, k);
            var f = FoldInFor(data, k);
            double s = 0;
            int c = 0;
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < data.MeasuredColumns(k); j++)
                {
                    if (i == 0 && j == 0) continue;
                    double r = data.Element(k, i, j) - Folded(m, f, i, j);
                    s += r * r;
                    c++;
                }
            perLed[k] = c > 0 ? Math.Sqrt(s / c) : double.NaN;
            ss += s;
            n += c;
        }
        return n > 0 ? Math.Sqrt(ss / n) : double.NaN;
    }

    // ---- the fit ---------------------------------------------------------------------------------------------------

    /// <summary>One coordinate the optimizer varies: a parameter, or one of a fringe term's (A·cosφ, A·sinφ).</summary>
    private sealed class Coord
    {
        public Parameter P;             // the parameter (direct), or the amplitude of a pair
        public Pair Pair;               // non-null: one half of a fringe pair
        public bool IsB;                // the pair's A·sinφ half
        public double Min = double.NegativeInfinity, Max = double.PositiveInfinity;
        public bool Clamp = true;       // false: the bounds only turn a derivative's step inward (the error pass)
        public bool Grid;               // searched over its range first
        public double Get() => Pair == null ? P.Value : IsB ? Pair.B : Pair.A;

        /// <summary>Sets this coordinate alone (a pair half with the other half as it is).</summary>
        public void Set(double v)
        {
            if (Pair == null) { P.SetValueSilently(Clamp ? Math.Clamp(v, Min, Max) : v); return; }
            if (IsB) Pair.B = v; else Pair.A = v;
            Pair.Write(cap: false);
        }
        public double Step(double v) => Pair == null && P.Unit == "" && Math.Abs(v) < 1 ? 1e-7 : 1e-6 * Math.Max(1, Math.Abs(v));
    }

    private sealed class Pair
    {
        public Parameter Amp, Phase;
        public double A, B;   // A·cosφ and A·sinφ
        public double Cap = double.PositiveInfinity;   // the largest amplitude the bounds allow
        public void Read() { double ph = Phase.Value * Math.PI / 180; A = Amp.Value * Math.Cos(ph); B = Amp.Value * Math.Sin(ph); }

        /// <summary>The amplitude and phase from (A, B); with <paramref name="cap"/> the amplitude held to <see cref="Cap"/>
        /// first, A and B scaled with it.</summary>
        public void Write(bool cap)
        {
            double r = Math.Sqrt(A * A + B * B);
            if (cap && r > Cap) { A *= Cap / r; B *= Cap / r; r = Cap; }
            Amp.SetValueSilently(r);
            Phase.SetValueSilently(A == 0 && B == 0 ? Phase.Value : Math.Atan2(B, A) * 180 / Math.PI);
        }
    }

    private sealed class Problem
    {
        public ElementModel Model;
        public MuellerData Data;
        public int[] Leds;
        public (double[] W, double[] Wt)[] Nodes;
        public List<Coord> Coords;
        public int N;

        public double[] Residuals()
        {
            var r = new double[N];
            int p = 0;
            foreach (int k in Leds)
            {
                var m = LedMatrix(Model, k, Nodes[k]);
                var f = FoldInFor(Data, k);
                for (int i = 0; i < 4; i++)
                    for (int j = 0; j < Data.MeasuredColumns(k); j++)
                    {
                        if (i == 0 && j == 0) continue;
                        r[p++] = Folded(m, f, i, j) - Data.Element(k, i, j);
                    }
            }
            return r;
        }

        public double[] Get() => Coords.Select(c => c.Get()).ToArray();

        /// <summary>Sets every coordinate: a pair once both its halves are, its amplitude held to its bounds.</summary>
        public void Set(double[] x)
        {
            for (int i = 0; i < Coords.Count; i++)
            {
                var c = Coords[i];
                if (c.Pair == null) c.Set(x[i]);
                else if (c.IsB) c.Pair.B = x[i];
                else c.Pair.A = x[i];
            }
            foreach (var c in Coords) if (c.Pair != null && !c.IsB) c.Pair.Write(cap: true);
        }
    }

    /// <summary>
    /// Fits <paramref name="model"/> (its fitted parameters, in place: values written with SetValueSilently, so the caller
    /// notifies) to <paramref name="data"/>. <paramref name="progress"/> gets short status text during a grid search.
    /// </summary>
    public static ElementFitResult Fit(ElementModel model, MuellerData data, CancellationToken ct = default, IProgress<string> progress = null)
    {
        if (data == null) return new ElementFitResult { Message = "No Mueller matrix measurement to fit." };
        model.SetLeds(data.Wavelengths);
        var leds = UsableLeds(data);
        if (leds.Length == 0) return new ElementFitResult { Message = "The measurement has no solved LED to fit." };
        // Retarder + polarizer + retarder: the matrix is the outer product of the two face states (the light it sends out and
        // the state it passes), four numbers at a wavelength, for the axis, both offsets and both retardances; with all five
        // fitted one direction is flat and the fit stops anywhere along it.
        if (model.Kind == ElementKind.Polarizer && model.Concept == PolarizerConcept.RetarderBoth
            && new[] { ElementModel.AxisKey, ElementModel.InOffsetKey, ElementModel.OutOffsetKey, ElementModel.InRetKey, ElementModel.OutRetKey }
                .All(k => model.Term(k)?.Active().Any(p => p.Fit) == true))
            return new ElementFitResult { Message = ElementModel.RetarderBothLimit };

        var coords = BuildCoords(model, leds);
        if (coords.Count == 0)
        {
            double rms0 = Rms(model, data, out var per0);
            return new ElementFitResult { Succeeded = true, Message = "Nothing to fit (no parameter is set to Fit).", Rmse = rms0, LedRms = per0 };
        }

        var prob = new Problem
        {
            Model = model, Data = data, Leds = leds, Coords = coords,
            Nodes = Enumerable.Range(0, data.Wavelengths.Length).Select(k => leds.Contains(k) ? Nodes(model, data, k, forSearch: true) : (null, null)).ToArray(),
        };
        prob.N = leds.Sum(k => 4 * data.MeasuredColumns(k) - 1);
        if (prob.N <= coords.Count)
            return new ElementFitResult { Message = $"Too many parameters: {coords.Count} to fit from {prob.N} measured elements." };

        var start = prob.Get();
        int iterations = 0;
        // The full fit from a start, kept when it ends lower than the best so far.
        double finalCost = double.NaN;
        double[] xf = null;
        void Finish(double[] from)
        {
            progress?.Report("Fitting…");
            prob.Set(from);
            var (cost, x, it) = Lm(prob, fixedIndex: -1, maxIter: 300, ct);
            iterations += it;
            if (xf == null || cost < finalCost || double.IsNaN(finalCost)) { finalCost = cost; xf = x; }
        }

        // Grid search: each gridded coordinate over its range, everything else fitted (briefly) from the best point so far at
        // each step. The full fit then starts from the search's few deepest local minima (an alias can be the deepest grid
        // point while the true count's minimum is the next one), and a next search from the best it reached.
        var grid = coords.Select((c, i) => (c, i)).Where(t => t.c.Grid).ToList();
        var searches = new List<ElementSearch>();
        foreach (var (gc, gi) in grid)
        {
            var x0 = xf ?? start;
            var sv = new List<double>();
            var sr = new List<double>();
            var sx = new List<double[]>();
            double inc = gc.P.Increment, lo = gc.P.Min, hi = gc.P.Max;
            int steps = (int)Math.Min(MaxGridSteps, Math.Floor((hi - lo) / inc + 1e-9) + 1);
            if (steps == MaxGridSteps) inc = (hi - lo) / (MaxGridSteps - 1);   // a very fine step over a wide range: capped
            for (int s = 0; s < steps; s++)
            {
                ct.ThrowIfCancellationRequested();
                if (s % 4 == 0) progress?.Report($"Searching {Label(gc.P)}: {lo + s * inc:0.##} of {hi:0.##}");
                var x = x0.ToArray();
                x[gi] = lo + s * inc;
                prob.Set(x);
                var (cost, xs, it) = Lm(prob, fixedIndex: gi, maxIter: 12, ct);
                iterations += it;
                sv.Add(lo + s * inc);
                sr.Add(Math.Sqrt(cost / prob.N));
                sx.Add(xs);
            }
            searches.Add(new ElementSearch(ResultName(model, gc.P), sv.ToArray(), sr.ToArray()));
            var minima = Enumerable.Range(0, sr.Count).Where(q => (q == 0 || sr[q] < sr[q - 1]) && (q == sr.Count - 1 || sr[q] <= sr[q + 1]))
                .OrderBy(q => sr[q]).Take(SearchStarts).ToList();
            foreach (int q in minima) Finish(sx[q]);
        }
        // With several searches (each held the later ones' coordinates where they started), the start before them too.
        if (grid.Count != 1 || xf == null) Finish(start);
        // A model that can't be computed somewhere it went (a NaN misfit): no result, the start put back.
        if (!double.IsFinite(finalCost))
        {
            prob.Set(start);
            return new ElementFitResult { Message = "The fit gave no finite misfit: the model can't be computed at its values." };
        }
        prob.Set(xf);

        // Errors in the parameters as the user sees them (A and φ themselves): the Jacobian at the solution, which this leaves
        // as it is; then the values tidied (moved to equivalent ones inside their bounds: the matrix stays the same).
        var direct = BuildCoords(model, leds, forErrors: true);
        var dprob = new Problem { Model = model, Data = data, Leds = leds, Coords = direct, Nodes = prob.Nodes, N = prob.N };
        var sigma = Sigmas(dprob);
        double rms = Rms(model, data, out var perLed);
        Tidy(model, direct.Select(c => c.P).ToList());

        var values = new List<(string, double)>();
        var errors = new Dictionary<string, double>();
        for (int i = 0; i < direct.Count; i++)
        {
            string name = ResultName(model, direct[i].P);
            values.Add((name, direct[i].P.Value));
            if (double.IsFinite(sigma[i])) errors[name] = Z90 * sigma[i];
        }
        return new ElementFitResult
        {
            Succeeded = true, Rmse = rms, LedRms = perLed, Points = prob.N, Parameters = coords.Count, Iterations = iterations,
            Values = values, Errors90 = errors, Searches = searches,
        };
    }

    /// <summary>The fit's coordinates: every fitted parameter of the active terms (a fringe term's amplitude and phase as the
    /// pair where they can be). <paramref name="forErrors"/>: each parameter on its own and nothing clamped (the error pass).</summary>
    private static List<Coord> BuildCoords(ElementModel model, int[] usableLeds, bool forErrors = false)
    {
        var list = new List<Coord>();
        foreach (var t in model.ActiveTerms)
        {
            double cap = double.PositiveInfinity;
            bool pair = !forErrors && t.Mode == TermMode.Fringes && t.Amplitude.Fit && t.Phase.Fit && Pairable(t, out cap);
            foreach (var p in t.Active())
            {
                if (!p.Fit) continue;
                // An LED the fit can't use (not solved, or left out by the instrument) has nothing to fit its own values to.
                if (usableLeds != null && t.PerLed.IndexOf(p) is var led && led >= 0 && Array.IndexOf(usableLeds, led) < 0) continue;
                if (p == t.Peaks && model.PeaksFollow(t) != null) continue;   // shared: the fast axis's Peaks
                if (pair && p == t.Phase) continue;                            // part of the pair below
                if (pair && p == t.Amplitude)
                {
                    var pr = new Pair { Amp = t.Amplitude, Phase = t.Phase, Cap = cap };
                    pr.Read();
                    list.Add(new Coord { P = t.Amplitude, Pair = pr });
                    list.Add(new Coord { P = t.Phase, Pair = pr, IsB = true });
                    continue;
                }
                var c = Direct(model, t, p);
                c.Clamp = !forErrors;
                c.Grid = !forErrors && p.Increment > 0 && p.Max > p.Min;
                list.Add(c);
            }
        }
        return list;
    }

    /// <summary>A parameter as a coordinate of its own, clamped to its bounds; but an angle, a phase or a polarizer's face
    /// retardance whose bounds span a whole period (the defaults) runs free (a bound there traps the fit at ±90° or ±180°
    /// while the same matrix lies just across it), and <see cref="Tidy"/> brings it back inside them.</summary>
    private static Coord Direct(ElementModel model, ElementTerm t, Parameter p)
    {
        var c = new Coord { P = p };
        double period = Period(model, t, p);
        if (p.Max > p.Min && !(period > 0 && p.Max - p.Min >= period)) { c.Min = p.Min; c.Max = p.Max; }
        return c;
    }

    /// <summary>The period (deg) of a parameter in the model's matrix, 0 for none: an axis, an axis offset or a rotation
    /// repeats every 180°, a fringe phase every 360°, a polarizer's face retardance (per LED or constant) every 360° (a
    /// retarder's own retardance is its plate's order and isn't wrapped).</summary>
    private static double Period(ElementModel model, ElementTerm t, Parameter p)
    {
        if (p == t.Phase) return 360;
        bool value = p == t.Constant || t.PerLed.Contains(p);
        if (t.IsAngle && (value || p == t.C0)) return 180;
        if (t.IsRetardance && model.Kind == ElementKind.Polarizer && value) return 360;
        return 0;
    }

    /// <summary>A fringe term's amplitude and phase can be fitted as the pair (A·cosφ, A·sinφ): the phase free over a whole turn
    /// and the amplitude's bounds holding every amplitude from 0 to their largest, <paramref name="cap"/> (symmetric, as the
    /// defaults are, or from 0).</summary>
    private static bool Pairable(ElementTerm t, out double cap)
    {
        var a = t.Amplitude;
        var ph = t.Phase;
        cap = a.Max > a.Min ? a.Max : double.PositiveInfinity;
        bool phaseFree = !(ph.Max > ph.Min) || ph.Max - ph.Min >= 360;
        bool fromZero = !(a.Max > a.Min) || (a.Max > 0 && a.Min <= 0 && a.Min >= -a.Max);
        return phaseFree && fromZero;
    }

    /// <summary>Levenberg–Marquardt from the problem's current point; <paramref name="fixedIndex"/> ≥ 0 holds that coordinate.
    /// Returns the cost (sum of squares), the point and the iterations.</summary>
    private static (double Cost, double[] X, int Iterations) Lm(Problem prob, int fixedIndex, int maxIter, CancellationToken ct)
    {
        // From inside the bounds, so the point and the model agree (the Jacobian moves one coordinate and puts it back).
        prob.Set(prob.Get());
        var x = prob.Get();
        int n = x.Length;
        var r = prob.Residuals();
        double cost = Dot(r, r);
        double lambda = 1e-3;
        int it = 0;
        bool converged = false;
        var free = Enumerable.Range(0, n).Where(i => i != fixedIndex).ToArray();
        int m = free.Length;
        if (m == 0) return (cost, x, 0);
        for (; it < maxIter && !converged; it++)
        {
            ct.ThrowIfCancellationRequested();
            var jac = Jacobian(prob, x, r, free);
            var a = new double[m, m];
            var g = new double[m];
            for (int p = 0; p < m; p++)
            {
                for (int q = p; q < m; q++)
                {
                    double s = 0;
                    var jp = jac[p];
                    var jq = jac[q];
                    for (int i = 0; i < r.Length; i++) s += jp[i] * jq[i];
                    a[p, q] = s;
                    a[q, p] = s;
                }
                double gs = 0;
                for (int i = 0; i < r.Length; i++) gs += jac[p][i] * r[i];
                g[p] = gs;
            }
            bool improved = false;
            while (lambda < 1e12)
            {
                var aug = new double[m, m + 1];
                for (int p = 0; p < m; p++)
                {
                    for (int q = 0; q < m; q++) aug[p, q] = a[p, q];
                    aug[p, p] += lambda * Math.Max(a[p, p], 1e-12);
                    aug[p, m] = -g[p];
                }
                var d = ElementMath.Solve(aug, m);
                if (d == null) { lambda *= 10; continue; }
                var xn = x.ToArray();
                for (int p = 0; p < m; p++) xn[free[p]] += d[p];
                prob.Set(xn);
                xn = prob.Get();   // clamped
                var rn = prob.Residuals();
                double cn = Dot(rn, rn);
                if (cn < cost)
                {
                    bool small = cost - cn <= 1e-12 * cost + 1e-30;
                    x = xn; r = rn; cost = cn;
                    lambda = Math.Max(lambda / 3, 1e-12);
                    improved = true;
                    converged = small;
                    break;
                }
                lambda *= 4;
            }
            if (!improved) { prob.Set(x); break; }
        }
        prob.Set(x);
        return (cost, x, it);
    }

    private static double[][] Jacobian(Problem prob, double[] x, double[] r, int[] free)
    {
        var jac = new double[free.Length][];
        for (int p = 0; p < free.Length; p++)
        {
            int i = free[p];
            var c = prob.Coords[i];
            double h = c.Step(x[i]);
            // Step inward at an upper bound.
            if (c.Pair == null && x[i] + h > c.Max) h = -h;
            // Only this coordinate moves, and it is put back as it was: nothing else is set again (or clamped).
            c.Set(x[i] + h);
            double hEff = c.Get() - x[i];
            var rh = prob.Residuals();
            c.Set(x[i]);
            var col = new double[r.Length];
            if (hEff != 0) for (int k = 0; k < r.Length; k++) col[k] = (rh[k] - r[k]) / hEff;
            jac[p] = col;
        }
        return jac;
    }

    /// <summary>1 σ of every coordinate: √((JᵀJ)⁻¹ᵢᵢ·SSR/(n − p)); NaN where singular.</summary>
    private static double[] Sigmas(Problem prob)
    {
        var x = prob.Get();
        int n = x.Length;
        var r = prob.Residuals();
        var free = Enumerable.Range(0, n).ToArray();
        var jac = Jacobian(prob, x, r, free);
        var sig = Enumerable.Repeat(double.NaN, n).ToArray();
        // A coordinate the data don't see (its column all but 0) gets no error and stays out of the inversion, so the others
        // still get theirs.
        var diag = Enumerable.Range(0, n).Select(p => Dot(jac[p], jac[p])).ToArray();
        double dmax = diag.Length > 0 ? diag.Max() : 0;
        var ok = Enumerable.Range(0, n).Where(p => diag[p] > 1e-20 * dmax && diag[p] > 0).ToArray();
        int m = ok.Length;
        if (m == 0) return sig;
        var a = new double[m, 2 * m];
        for (int p = 0; p < m; p++)
        {
            for (int q = 0; q < m; q++) a[p, q] = Dot(jac[ok[p]], jac[ok[q]]);
            a[p, m + p] = 1;
        }
        var inv = Invert(a, m);
        double s2 = prob.N > m ? Dot(r, r) / (prob.N - m) : double.NaN;
        for (int i = 0; i < m; i++) sig[ok[i]] = inv != null && inv[i, i] > 0 ? Math.Sqrt(inv[i, i] * s2) : double.NaN;
        return sig;
    }

    private static double[,] Invert(double[,] a, int n)
    {
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
            if (Math.Abs(a[piv, c]) < 1e-300) return null;
            if (piv != c) for (int k = 0; k < 2 * n; k++) (a[c, k], a[piv, k]) = (a[piv, k], a[c, k]);
            double d = a[c, c];
            for (int k = 0; k < 2 * n; k++) a[c, k] /= d;
            for (int r = 0; r < n; r++)
            {
                if (r == c) continue;
                double f = a[r, c];
                if (f == 0) continue;
                for (int k = 0; k < 2 * n; k++) a[r, k] -= f * a[c, k];
            }
        }
        var inv = new double[n, n];
        for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) inv[i, j] = a[i, n + j];
        return inv;
    }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    /// <summary>After a fit, each value it varied (<paramref name="varied"/>; null: every fitted parameter of the active terms)
    /// moved to its equivalent inside its bounds nearest the usual range: an angle (axes, offsets and rotations repeat every
    /// 180°) nearest (−90°, 90°], a phase or a polarizer's face retardance nearest (−180°, 180°], per-LED values nearest their
    /// own mean (a fitted per-LED value at an LED the fit couldn't use goes with them); and a negative fringe amplitude made
    /// positive (phase + 180°) where both were varied. The matrix stays the same; a value with no equivalent inside its
    /// bounds, and every other value the fit didn't vary, stays as it is.</summary>
    public static void Tidy(ElementModel model, ICollection<Parameter> varied = null)
    {
        foreach (var t in model.ActiveTerms)
        {
            var tidy = t.Active().Where(p => varied?.Contains(p) ?? p.Fit).ToList();
            var amp = t.Amplitude;
            if (t.Mode == TermMode.Fringes && amp.Value < 0 && tidy.Contains(amp) && tidy.Contains(t.Phase)
                && Inside(amp, -amp.Value) && Inside(t.Phase, Image(t.Phase.Value + 180, 360, t.Phase, t.Phase.Value + 180)))
            {
                amp.SetValueSilently(-amp.Value);
                t.Phase.SetValueSilently(t.Phase.Value + 180);
            }
            // Per-LED values about their own mean (itself so placed), not one by one: an axis near 90° stays on one branch
            // instead of splitting into +89° and −89° (which a smooth series or the joining between LEDs would cross). The
            // term's other fitted LEDs (ones the fit couldn't use) go with them, or the joined curve would swing between.
            var perLed = tidy.Where(p => t.PerLed.Contains(p) && double.IsFinite(p.Value)).ToList();
            if (perLed.Count > 0 && Period(model, t, perLed[0]) is var period && period > 0)
            {
                double mean = Wrap(CircularMean(perLed.Select(p => p.Value), period), period);
                foreach (var p in t.PerLed.Where(q => (q.Fit || perLed.Contains(q)) && double.IsFinite(q.Value)))
                    p.SetValueSilently(Image(p.Value, period, p, mean));
            }
            foreach (var p in tidy)
            {
                double per = Period(model, t, p);
                if (per > 0 && double.IsFinite(p.Value) && !t.PerLed.Contains(p)) p.SetValueSilently(Image(p.Value, per, p, Wrap(p.Value, per)));
            }
        }
    }

    /// <summary>Of <paramref name="v"/> + k·period, the one inside the parameter's bounds (any, without bounds) nearest
    /// <paramref name="target"/>; v itself when none is inside.</summary>
    private static double Image(double v, double period, Parameter p, double target)
    {
        double best = v + period * Math.Round((target - v) / period);
        if (Inside(p, best)) return best;
        double lo = v + period * Math.Ceiling((p.Min - v) / period), hi = v + period * Math.Floor((p.Max - v) / period);
        if (lo > hi) return v;
        return Math.Abs(lo - target) <= Math.Abs(hi - target) ? lo : hi;
    }

    private static bool Inside(Parameter p, double v) => !(p.Max > p.Min) || (v >= p.Min && v <= p.Max);

    /// <summary><paramref name="v"/> wrapped into (−period/2, period/2].</summary>
    private static double Wrap(double v, double period)
    {
        double w = v % period;
        if (w > period / 2) w -= period;
        if (w <= -period / 2) w += period;
        return w;
    }

    /// <summary>The mean of values with a period, about the circle (a set around ±90° of an axis doesn't average to 0).</summary>
    private static double CircularMean(IEnumerable<double> v, double period)
    {
        double s = 0, c = 0, k = 2 * Math.PI / period;
        foreach (var x in v) { s += Math.Sin(k * x); c += Math.Cos(k * x); }
        return Math.Atan2(s, c) / k;
    }

    // ---- names -----------------------------------------------------------------------------------------------------

    /// <summary>A parameter's short label within its term ("c0", "Peaks", "448 nm", …).</summary>
    public static string Label(Parameter p)
    {
        string n = p.Name;
        int at = n.IndexOf('@');
        if (at >= 0) return n[(at + 1)..];
        int dot = n.LastIndexOf('.');
        string part = dot >= 0 ? n[(dot + 1)..] : "";
        return part switch
        {
            "c0" => "c0",
            "c1" => "c1",
            "c2" => "c2",
            "amp" => "Amplitude",
            "peaks" => "Peaks",
            "phase" => "Phase",
            _ => n,
        };
    }

    /// <summary>The name a parameter has in the Results panel: "Fast axis", "Retardance c0", "Fast axis Peaks",
    /// "Rotary power 448 nm"; a fringe term's offset and slope are its c0 and c1.</summary>
    public static string ResultName(ElementModel model, Parameter p)
    {
        var t = model.Terms.FirstOrDefault(x => x.Active().Contains(p) || x.PerLed.Contains(p));
        if (t == null) return p.Name;
        if (p == t.Constant) return t.Label;
        int led = t.PerLed.IndexOf(p);
        if (led >= 0) return led < model.LedWavelengths.Length ? $"{t.Label} {model.LedWavelengths[led]:0} nm" : $"{t.Label} LED {led + 1}";
        string part = Label(p);
        if (t.Mode == TermMode.Fringes && p == t.C0) part = "offset";
        if (t.Mode == TermMode.Fringes && p == t.C1) part = "slope";
        return $"{t.Label} {part}";
    }

    /// <summary>Starting values from the measurement: a retarder's fast axis, retardance (in its current mode) and rotary
    /// power from FS Studio's waveplate fit (<see cref="WaveplateFit"/>, in the description the seeded model fits best); a
    /// polarizer's axis from its polarizer fit, and its Kleim γ ellipticities from m14 and m41.</summary>
    public static void Seed(ElementModel model, MuellerData data)
    {
        if (data == null) return;
        model.SetLeds(data.Wavelengths);
        try
        {
            if (model.Kind == ElementKind.Retarder)
            {
                var wf = WaveplateFit.Fit(data);
                if (wf == null) return;
                var rot = model.Term(ElementModel.RotationKey);
                var rho = wf.Model.GammaDeg.Where(double.IsFinite).Select(g => -g / 2).ToArray();
                if (rho.Length > 0) rot.Constant.Value = rho.Average();
                if (double.IsFinite(wf.ThetaDeg)) SeedRetardance(model, data, wf);
            }
            else
            {
                var pf = PolarizerFit.Fit(data);
                if (pf != null && double.IsFinite(pf.ThetaDeg)) model.Term(ElementModel.AxisKey).Constant.Value = pf.ThetaDeg;
                SeedEllipticities(model, data);
            }
        }
        catch
        {
            // starting values only: the defaults stay
        }
    }

    /// <summary>Kleim γ's entrance and exit ellipticities from m14 = sin 2γin and m41 = sin 2γout, which don't depend on the
    /// polarizer's azimuth, averaged over the LEDs that measure them; the coherent leak a′ from m44 ≈ 2a′ (also independent of
    /// the azimuth), or from m33 in the polarizer's frame where the fourth column isn't measured; the incoherent leak from
    /// |D| = (1 − ε − a′²)/(1 + ε + a′²). Without a fourth column (no source waveplate) γin can't be measured, so it is held.</summary>
    private static void SeedEllipticities(ElementModel model, MuellerData data)
    {
        var leds = UsableLeds(data);
        double a = 0;
        if (model.Term(ElementModel.CoherentReKey) is { } coh)
        {
            double th = model.Axis(data.Wavelengths.Length > 0 ? data.Wavelengths[0] : 500);
            double c2 = Math.Cos(4 * th * Math.PI / 180), s2 = Math.Sin(4 * th * Math.PI / 180);
            var v = leds.Select(k =>
            {
                if (data.MeasuredColumns(k) == MuellerData.AllColumns) return data.Element(k, 3, 3) / 2;
                // m33 in the polarizer's frame: R(θ)·M·R(−θ) for the 2-3 block (m22, m23, m32, m33 measured in 12 elements)
                double m22 = data.Element(k, 1, 1), m23 = data.Element(k, 1, 2), m32 = data.Element(k, 2, 1), m33 = data.Element(k, 2, 2);
                return ((m22 + m33) / 2 - ((m22 - m33) / 2 * c2 + (m23 + m32) / 2 * s2)) / 2;
            }).Where(double.IsFinite).ToArray();
            if (v.Length > 0) { a = Math.Clamp(v.Average(), -0.5, 0.5); coh.Constant.Value = a; }
        }
        if (model.Term(ElementModel.LeakKey) is { } leak)
        {
            var d = leds.Select(k =>
            {
                double s = 0;
                for (int j = 1; j < data.MeasuredColumns(k); j++) s += data.Element(k, 0, j) * data.Element(k, 0, j);
                return Math.Sqrt(s);
            }).Where(double.IsFinite).ToArray();
            if (d.Length > 0) { double dm = Math.Min(1, d.Average()); leak.Constant.Value = Math.Clamp((1 - dm) / (1 + dm) - a * a, 0, 1); }
        }
        var gin = model.Term(ElementModel.GammaInKey);
        var gout = model.Term(ElementModel.GammaOutKey);
        if (gin == null || gout == null) return;
        double Gamma(int row, int col)
        {
            var v = leds.Where(k => col < data.MeasuredColumns(k)).Select(k => data.Element(k, row, col)).Where(double.IsFinite).ToArray();
            return v.Length == 0 ? double.NaN : Math.Clamp(0.5 * Math.Asin(Math.Clamp(v.Average(), -1, 1)) * 180 / Math.PI, -44.9, 44.9);
        }
        double o = Gamma(3, 0);
        if (double.IsFinite(o)) gout.Constant.Value = o;
        if (!data.HasColumn4) gin.Constant.Fit = false;
        else if (Gamma(0, 3) is var i && double.IsFinite(i)) gin.Constant.Value = i;
    }

    /// <summary>The most whole turns of δ at the middle LED <see cref="Seed"/> tries (20: a retardation of about 12 µm).</summary>
    private const int SeedTurns = 20;

    /// <summary>Another description replaces WaveplateFit's own as the seed only when its misfit is below this share of the own's.</summary>
    private const double SeedClearlyBetter = 0.8;

    /// <summary>
    /// The retarder's fast axis and retardance from <paramref name="wf"/>. The matrices have many descriptions (θ + 90° with
    /// −δ; whole turns of δ at each LED); WaveplateFit reports δ in [0°, 180°] at its middle LED, carried on from LED to LED.
    /// For a plate over a half wave there that is not the plate's own (its retardation then runs with λ, which the smooth series
    /// can't follow), so the others are tried too, flipped or not and turned at the middle LED, every other LED turned to keep
    /// the retardation nearest its neighbour's (one plate), and the one the seeded model fits best at the LED peaks is kept;
    /// WaveplateFit's own unless another is clearly better (air and weak retarders keep it).
    /// </summary>
    private static void SeedRetardance(ElementModel model, MuellerData data, WaveplateFit wf)
    {
        bool bandwidth = model.LedBandwidth;
        // Scored without the LED bandwidth: a high order's band average washes the retarding block out, which would pass for
        // the depolarization of a sample that isn't a clean retarder.
        model.LedBandwidth = false;
        try { SeedRetardanceAtPeaks(model, data, wf); }
        finally { model.LedBandwidth = bandwidth; }
    }

    private static void SeedRetardanceAtPeaks(ElementModel model, MuellerData data, WaveplateFit wf)
    {
        var axis = model.Term(ElementModel.AxisKey);
        var ret = model.Term(ElementModel.RetardanceKey);
        var delta = wf.Model.DeltaDeg;
        var lam = wf.Model.Wavelengths;   // WaveplateFit's LEDs: wf.Leds[q] is the measurement's LED of its q
        var order = Enumerable.Range(0, delta.Length).Where(q => double.IsFinite(lam[q]) && double.IsFinite(delta[q])).OrderBy(q => lam[q]).ToArray();
        if (order.Length == 0) return;

        // The axis and every LED's δ (an LED WaveplateFit didn't fit: the nearest fitted LED's retardation, δ = 360°·R/λ) set
        // through the retardance's own mode; returns the seeded model's misfit.
        double Apply(double theta, double[] d)
        {
            var mode = ret.Mode;
            ret.SetMode(TermMode.PerLed, model);
            for (int k = 0; k < ret.PerLed.Count && k < model.LedWavelengths.Length; k++)
            {
                double w = model.LedWavelengths[k];
                int q = Array.IndexOf(wf.Leds, k);
                if (q >= 0 && Array.IndexOf(order, q) >= 0) ret.PerLed[k].Value = d[q];
                else if (double.IsFinite(w))
                {
                    q = order.OrderBy(o => Math.Abs(lam[o] - w)).First();
                    ret.PerLed[k].Value = d[q] * lam[q] / w;
                }
            }
            ret.SetMode(mode, model);
            axis.Constant.Value = Wrap(theta, 180);
            return Rms(model, data, out _);
        }

        double ownRms = Apply(wf.ThetaDeg, delta);
        double bestRms = double.PositiveInfinity, bestTheta = wf.ThetaDeg;
        double[] best = null;
        int mid = (order.Length - 1) / 2;
        for (int flip = 0; flip < 2; flip++)
            for (int j = -SeedTurns; j <= SeedTurns; j++)
            {
                double sign = flip == 0 ? 1 : -1;
                var d = new double[delta.Length];
                d[order[mid]] = sign * delta[order[mid]] + 360 * j;
                for (int i = mid + 1; i < order.Length; i++) d[order[i]] = Turned(sign * delta[order[i]], lam[order[i]], d[order[i - 1]] * lam[order[i - 1]]);
                for (int i = mid - 1; i >= 0; i--) d[order[i]] = Turned(sign * delta[order[i]], lam[order[i]], d[order[i + 1]] * lam[order[i + 1]]);
                // (θ + 90°, −δ) is the same plate (and the same candidate, negated): the one with a positive retardation.
                if (!(order.Sum(q => d[q] * lam[q]) > 0)) continue;
                double rms = Apply(wf.ThetaDeg + 90 * flip, d);
                if (rms < bestRms) { bestRms = rms; best = d; bestTheta = wf.ThetaDeg + 90 * flip; }
            }
        if (best != null && bestRms < SeedClearlyBetter * ownRms) Apply(bestTheta, best);
        else Apply(wf.ThetaDeg, delta);
    }

    /// <summary>δ + k·360°, the turn whose retardation δ·λ/360° is nearest a neighbour's, given as its δ·λ (<paramref name="deltaLambda"/>).</summary>
    private static double Turned(double delta, double lambda, double deltaLambda) => delta + 360 * Math.Round((deltaLambda / lambda - delta) / 360);

    // ---- per-LED values from the measurement -------------------------------------------------------------------------

    /// <summary>Each active term's value at every LED from the measured matrix: a copy of the model with every term per LED
    /// (starting from the model's values there, so each LED's description is the one nearest the model's) fitted with the
    /// same parameters free as the model's terms. A held term (no parameter set to Fit) isn't measured: NaN. Null without
    /// data.</summary>
    public static ElementLedValues PerLedValues(ElementModel model, MuellerData data, CancellationToken ct = default) =>
        PerLedValues(model, data, heldToo: false, ct);

    /// <summary><paramref name="heldToo"/>: every term's value at every point, a held term's the model's own (the LED-averaged
    /// model, <see cref="Convolved"/>: its curves are whole however much is fitted).</summary>
    private static ElementLedValues PerLedValues(ElementModel model, MuellerData data, bool heldToo, CancellationToken ct)
    {
        if (data == null) return null;
        var m = model.Clone();
        m.SetLeds(data.Wavelengths);
        m.LedBandwidth = false;   // per-LED values are constant across a band: the average is the matrix itself
        // Every term's values at the LEDs before any mode switches: the rotary power's fringes follow the fast axis's Peaks
        // only while that is in fringes.
        var terms = m.ActiveTerms.ToList();
        var starts = terms.Select(t => m.LedWavelengths.Select((x, i) => t.Value(x, i, m)).ToArray()).ToList();
        for (int ti = 0; ti < terms.Count; ti++)
        {
            var t = terms[ti];
            bool fit = t.Active().Any(p => p.Fit);
            if (t.Mode != TermMode.PerLed) t.SetMode(TermMode.PerLed, m);
            for (int i = 0; i < t.PerLed.Count && i < starts[ti].Length; i++) t.PerLed[i].Value = starts[ti][i];
            foreach (var p in t.PerLed) { p.Fit = fit; p.Increment = 0; }
        }
        var leds = UsableLeds(data);
        var values = new Dictionary<string, double[]>();
        var errors = new Dictionary<string, double[]>();
        foreach (var t in m.ActiveTerms)
        {
            values[t.Key] = Enumerable.Repeat(double.NaN, data.Wavelengths.Length).ToArray();
            errors[t.Key] = Enumerable.Repeat(double.NaN, data.Wavelengths.Length).ToArray();
        }
        // LED by LED (their parameters don't interact): small problems, each from the model's values.
        foreach (int k in leds)
        {
            ct.ThrowIfCancellationRequested();
            var coords = new List<Coord>();
            foreach (var t in m.ActiveTerms)
            {
                var p = t.PerLed[k];
                if (!p.Fit) continue;
                coords.Add(Direct(m, t, p));
            }
            int n = 4 * data.MeasuredColumns(k) - 1;
            if (coords.Count > 0 && n > coords.Count)
            {
                var prob = new Problem
                {
                    Model = m, Data = data, Leds = new[] { k }, Coords = coords, N = n,
                    Nodes = Enumerable.Range(0, data.Wavelengths.Length).Select(i => i == k ? (new[] { data.Wavelengths[k] }, new[] { 1.0 }) : (null, null)).ToArray(),
                };
                var (_, x, _) = Lm(prob, -1, 200, ct);
                prob.Set(x);
                var sig = Sigmas(prob);
                foreach (var t in m.ActiveTerms)
                {
                    int ci = coords.FindIndex(c => c.P == t.PerLed[k]);
                    if (ci >= 0) errors[t.Key][k] = sig[ci];
                }
            }
            else if (!heldToo) continue;   // nothing fitted here: nothing measured
            foreach (var t in m.ActiveTerms)
                if (heldToo || t.PerLed[k].Fit) values[t.Key][k] = t.PerLed[k].Value;
        }
        Tidy(m);
        foreach (var t in m.ActiveTerms)
            foreach (int k in leds)
                if (double.IsFinite(values[t.Key][k])) values[t.Key][k] = t.PerLed[k].Value;
        var w = data.Wavelengths.ToArray();
        return new ElementLedValues
        {
            Wavelengths = w, Values = values, Errors = errors,
            Retardation = w.Select((x, k) => leds.Contains(k) ? m.Retardance(x, k) * x / 360.0 : double.NaN).ToArray(),
            Diattenuation = w.Select((x, k) => leds.Contains(k) ? m.Diattenuation(x, k) : double.NaN).ToArray(),
            DepolarizationIndex = w.Select((_, k) => leds.Contains(k) && data.MeasuredColumns(k) == MuellerData.AllColumns
                ? DepolarizationIndex((i, j) => data.Element(k, i, j)) : double.NaN).ToArray(),
        };
    }

    /// <summary>The depolarization index √((Σ mᵢⱼ² − m11²)/(3·m11²)) of a 4×4 matrix (given by element): 1 for a non-depolarizing
    /// matrix (Σ mᵢⱼ² = 4·m11²), 0 for the ideal depolarizer; noise can push a measured one slightly above 1.</summary>
    public static double DepolarizationIndex(Func<int, int, double> element)
    {
        double m11 = element(0, 0), s = 0;
        if (!(m11 != 0) || !double.IsFinite(m11)) return double.NaN;
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) s += element(i, j) * element(i, j);
        double v = (s - m11 * m11) / (3 * m11 * m11);
        return v >= 0 ? Math.Sqrt(v) : double.NaN;
    }

    /// <summary>
    /// The model as the instrument would read it at any LED centre wavelength: at each wavelength of <paramref name="grid"/>, the
    /// model averaged over an LED band peaking there, its shape joined between the LEDs either side (each LED's own, the
    /// measurement's or the factory FS-8 one: <see cref="LedLineshape.Interpolate"/>), and that averaged matrix's own terms (each
    /// point fitted on its own, as the measured LEDs are: near an LED solved for 12 elements to those 12, the fourth column
    /// folded in; a held term at the model's value) and depolarization index. Where fringes are faster than a band, it shows
    /// how much of them a measurement can see.
    /// </summary>
    public static ElementLedValues Convolved(ElementModel model, MuellerData data, double[] grid, CancellationToken ct = default)
    {
        var ledShapes = data.Wavelengths.Select((w, k) => !double.IsFinite(w) ? null
            : (data.LedLineshapes != null && k < data.LedLineshapes.Length ? data.LedLineshapes[k] : null) ?? DefaultLineshape(w)).ToArray();
        var leds = UsableLeds(data);
        var mats = new double[grid.Length][,];
        var shown = new double[grid.Length][,];   // as the measurement there would show it
        var fold = new double[grid.Length][];
        var m = model.Clone();   // with the LED bandwidth option off (the fit monochromatic at the peaks), so is this curve
        for (int g = 0; g < grid.Length; g++)
        {
            ct.ThrowIfCancellationRequested();
            double w = grid[g];
            var shape = LedLineshape.Interpolate(data.Wavelengths, ledShapes, w);
            // the model's own functions at this wavelength: per-LED terms joined between the LEDs (led = -1)
            var probe = new MuellerData { Wavelengths = new[] { w }, LedLineshapes = new[] { shape } };
            mats[g] = LedMatrix(m, -1, Nodes(m, probe, 0));
            shown[g] = mats[g];
            fold[g] = NoFold;
            int near = leds.Length == 0 ? -1 : leds.OrderBy(k => Math.Abs(data.Wavelengths[k] - w)).First();
            if (near >= 0 && data.MeasuredColumns(near) < MuellerData.AllColumns)
            {
                var c = data.FoldInAt(w);
                var s = new double[MuellerData.Rows, MuellerData.Columns];
                for (int i = 0; i < MuellerData.Rows; i++)
                    for (int j = 0; j < MuellerData.Columns; j++) s[i, j] = mats[g][i, j] + mats[g][i, 3] * c[j];
                shown[g] = s;
                fold[g] = c;
            }
        }
        var synth = new MuellerData { Wavelengths = grid.ToArray(), Matrix = shown, FoldIn = fold };
        var values = PerLedValues(model, synth, heldToo: true, ct);
        return new ElementLedValues
        {
            Wavelengths = values.Wavelengths, Values = values.Values, Errors = values.Errors, Retardation = values.Retardation,
            Diattenuation = values.Diattenuation,
            DepolarizationIndex = mats.Select(x => DepolarizationIndex((i, j) => x[i, j])).ToArray(),
            Matrices = mats,
        };
    }
}
