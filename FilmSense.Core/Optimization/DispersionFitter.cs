#nullable disable
using System;
using System.Collections.Generic;
using System.Threading;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Fits an oscillator layer (ε∞, the UV and IR poles and the oscillators) to a reference dielectric function, ε₁ and
/// ε₂ together. <see cref="Fit"/> is a bounded Levenberg-Marquardt fit of the parameters it is given;
/// <see cref="AutoBuild"/> builds the layer from nothing, one term at a time. The dispersion editor's Fit and Auto Osc
/// buttons run on these.
/// </summary>
internal static class DispersionFitter
{
    /// <summary>The reference on the points that take part in a fit (energies ascending), and the weight of each part
    /// (0 leaves it out).</summary>
    public sealed class Reference
    {
        public double[] Energy;          // eV
        public double[] Eps1, Eps2;
        public double Weight1 = 1.0, Weight2 = 1.0;
    }

    /// <summary>A fitted parameter and the range it may take in this fit.</summary>
    public readonly record struct Free(Parameter Parameter, double Min, double Max);

    /// <summary>
    /// Fits <paramref name="free"/> so the layer's ε matches the reference: bounded Levenberg-Marquardt on the
    /// residuals Weight1·Δε₁ and Weight2·Δε₂ (a parameter at a bound that the fit pushes outward is held there). It
    /// stops when an iteration lowers Σ residual² by less than <paramref name="tolerance"/> of its value. Returns
    /// Σ residual².
    /// </summary>
    public static double Fit(OscillatorParameters layer, IReadOnlyList<Free> free, Reference reference,
        int maxIterations = 200, double tolerance = 1e-8, CancellationToken ct = default)
    {
        var work = new Work(layer, reference);
        int count = free.Count, rows = work.Residual.Length;

        var x = new double[count];
        var term = new int[count];
        for (int j = 0; j < count; j++)
        {
            x[j] = Math.Clamp(free[j].Parameter.Value, free[j].Min, free[j].Max);
            free[j].Parameter.SetValueSilently(x[j]);
            term[j] = work.TermOf(free[j].Parameter);
        }

        double cost = work.EvaluateAll();
        if (count == 0 || rows == 0) return cost;

        var jacobian = new double[count][];
        for (int j = 0; j < count; j++) jacobian[j] = new double[rows];
        var gradient = new double[count];
        var normal = new double[count, count];
        var trial = new double[count];
        double damping = 1e-3;

        for (int iteration = 0; iteration < maxIterations && !ct.IsCancellationRequested; iteration++)
        {
            // Jacobian by forward differences; a parameter changes only its own term
            for (int j = 0; j < count; j++)
            {
                double h = 1e-6 * Math.Max(Math.Abs(x[j]), 1e-2);
                if (x[j] + h > free[j].Max) h = -h;
                free[j].Parameter.SetValueSilently(x[j] + h);
                work.Derivative(term[j], h, jacobian[j]);
                free[j].Parameter.SetValueSilently(x[j]);
            }

            for (int a = 0; a < count; a++)
            {
                double g = 0;
                for (int r = 0; r < rows; r++) g += jacobian[a][r] * work.Residual[r];
                gradient[a] = g;
                for (int b = a; b < count; b++)
                {
                    double s = 0;
                    for (int r = 0; r < rows; r++) s += jacobian[a][r] * jacobian[b][r];
                    normal[a, b] = normal[b, a] = s;
                }
            }

            // held this iteration: no effect on ε, or at a bound with the fit pushing outward
            var moving = new List<int>(count);
            for (int j = 0; j < count; j++)
            {
                bool outward = (x[j] <= free[j].Min && gradient[j] > 0) || (x[j] >= free[j].Max && gradient[j] < 0);
                if (normal[j, j] > 0 && !outward) moving.Add(j);
            }
            if (moving.Count == 0) break;

            bool stepped = false;
            double before = cost;
            for (int attempt = 0; attempt < 12 && !stepped; attempt++)
            {
                var step = DampedStep(normal, gradient, moving, damping);
                if (step != null)
                {
                    Array.Copy(x, trial, count);
                    for (int m = 0; m < moving.Count; m++)
                    {
                        int j = moving[m];
                        trial[j] = Math.Clamp(x[j] + step[m], free[j].Min, free[j].Max);
                    }
                    for (int j = 0; j < count; j++) free[j].Parameter.SetValueSilently(trial[j]);
                    double trialCost = work.TrialCost();
                    if (trialCost < cost)
                    {
                        Array.Copy(trial, x, count);
                        work.KeepTrial();
                        cost = trialCost;
                        damping = Math.Max(damping / 5, 1e-12);
                        stepped = true;
                        continue;
                    }
                }
                damping = Math.Min(damping * 5, 1e12);
            }

            if (!stepped)
            {
                for (int j = 0; j < count; j++) free[j].Parameter.SetValueSilently(x[j]);
                break;
            }
            if (before - cost <= tolerance * before) break;
        }

        return cost;
    }

    private const double PoleMargin = 0.25;      // eV between the data and the UV pole

    /// <summary>
    /// A parameter with the range it may take in a fit to a reference: its own, except that ε∞ stays at 1 or above and
    /// the UV pole stays above the data (<paramref name="dataMaxEv"/>, the highest data energy).
    /// </summary>
    public static Free Physical(OscillatorParameters layer, Parameter parameter, double dataMaxEv)
    {
        var bg = layer.Background;
        double min = ReferenceEquals(parameter, bg.Einf) ? 1.0
            : ReferenceEquals(parameter, bg.UVEn) ? dataMaxEv + PoleMargin
            : parameter.Min;
        return new Free(parameter, Math.Clamp(min, parameter.Min, parameter.Max), parameter.Max);
    }

    // ---- building a layer from nothing ----------------------------------------------------------------------

    private const int MaxOscillators = 8;
    private const double KeepRatio = 0.7;        // a term is kept when Σ residual² falls to this fraction or below
    private const int PlacesTried = 3;           // per round: the stretches of missing absorption that get candidates
    private const int Refined = 3;               // per round: the candidates refined together with everything
    private const double Coarse = 1e-4;          // the stopping tolerance of the fits made while building

    /// <summary>
    /// A reference with ε₁ and ε₂ each weighted by the misfit that counts as reproduced on its own curve:
    /// <paramref name="relative"/> of the curve's span (ε₁: max − min; ε₂: its maximum), at least
    /// <paramref name="absolute"/>. A fit's Σ residual² / (2·points) is then 1 when both are reproduced that well.
    /// </summary>
    public static Reference Balanced(double[] energy, double[] eps1, double[] eps2, bool useEps1 = true, bool useEps2 = true,
        double relative = 0.002, double absolute = 1e-4)
    {
        double min1 = double.PositiveInfinity, max1 = double.NegativeInfinity, max2 = 0;
        for (int i = 0; i < energy.Length; i++)
        {
            min1 = Math.Min(min1, eps1[i]); max1 = Math.Max(max1, eps1[i]);
            max2 = Math.Max(max2, eps2[i]);
        }
        return new Reference
        {
            Energy = energy, Eps1 = eps1, Eps2 = eps2,
            Weight1 = useEps1 && energy.Length > 0 ? 1.0 / Math.Max(relative * (max1 - min1), absolute) : 0.0,
            Weight2 = useEps2 && energy.Length > 0 ? 1.0 / Math.Max(relative * max2, absolute) : 0.0,
        };
    }

    /// <summary>
    /// Builds the layer from nothing to reproduce the reference (its energies ascending): ε∞ and the UV pole first, then
    /// one term at a time. Each round tries a free-carrier term (a Drude term where the reference absorbs at its red
    /// end; the IR pole where it is transparent there, or where the fit leaves the Drude term without broadening) and,
    /// at the three places where absorption is missing most, a Gaussian and a Tauc-Lorentz oscillator, each fitted to
    /// ε₁ and ε₂ together with the oscillators already there held fixed. The three best are then refined together with
    /// everything, best first, and the first that leaves every term inside its range and removes at least 30 % of
    /// Σ residual² is kept. Building stops when the reference is reproduced (RMS residual ≤ 1 in the reference's
    /// weights) or no term does that. ε∞ and the UV pole keep to <see cref="Physical"/> (<paramref name="dataMaxEv"/>:
    /// the highest data energy); no oscillator is narrower than <paramref name="minBroadeningEv"/>. Every parameter in
    /// use is left marked Fit. Returns the number of oscillators.
    /// </summary>
    public static int AutoBuild(OscillatorParameters layer, Reference reference, double dataMaxEv, double minBroadeningEv,
        CancellationToken ct = default)
    {
        int points = reference.Energy.Length;
        if (points == 0) return layer.Oscillators.Count;
        dataMaxEv = Math.Max(dataMaxEv, reference.Energy[^1]);
        var limits = new Limits(reference.Energy[0], dataMaxEv, minBroadeningEv);

        layer.Oscillators.Clear();
        var bg = layer.Background;
        bg.Einf.SetValueSilently(1.0);
        bg.IRAmp.SetValueSilently(0.0);
        bg.UVEn.SetValueSilently(Math.Max(dataMaxEv + PoleMargin + 1.0, 8.0));
        bg.UVAmp.SetValueSilently(Math.Clamp((reference.Eps1[0] - 1.0) * bg.UVEn.Value * bg.UVEn.Value, 0.0, bg.UVAmp.Max));
        bool irPole = false;

        double reproduced = 2.0 * points;
        double cost = Fit(layer, limits.Free(layer, irPole), reference, 200, Coarse, ct);
        bool building = true;
        while (building && !ct.IsCancellationRequested && cost > reproduced && layer.Oscillators.Count < MaxOscillators)
        {
            // every candidate, fitted with the oscillators already there held fixed
            var trials = new List<(double Cost, OscillatorParameters Layer, bool IrPole)>();
            void Try(OscillatorBase term, bool withIrPole)
            {
                var trial = layer.DeepClone();
                if (term != null) trial.Oscillators.Add(term);
                double trialCost = Fit(trial, limits.Free(trial, withIrPole, term), reference, 40, Coarse, ct);
                if (term == null || limits.Sensible(term)) trials.Add((trialCost, trial, withIrPole));
            }
            foreach (var (term, withIrPole) in Candidates(layer, reference, limits, irPole))
            {
                Try(term, withIrPole);
                // a Drude term the fit leaves without broadening is an IR pole
                if (term is DrudeOscillator drude && drude.Br.Value <= drude.Br.Min && !irPole) Try(null, true);
            }

            // the best of them, refined together with everything: the first that still makes sense and helps enough
            building = false;
            trials.Sort((a, b) => a.Cost.CompareTo(b.Cost));
            for (int t = 0; t < Math.Min(Refined, trials.Count) && !building; t++)
            {
                var (_, trial, withIrPole) = trials[t];
                double jointCost = Fit(trial, limits.Free(trial, withIrPole), reference, 100, Coarse, ct);
                building = jointCost <= KeepRatio * cost && trial.Oscillators.TrueForAll(limits.Sensible);
                if (!building) continue;
                Copy(trial, layer);
                (cost, irPole) = (jointCost, withIrPole);
            }
        }

        // the last fit runs to convergence; it is kept unless it drives a term to the edge of its range
        var polished = layer.DeepClone();
        Fit(polished, limits.Free(polished, irPole), reference, 300, ct: ct);
        if (polished.Oscillators.TrueForAll(limits.Sensible)) Copy(polished, layer);

        // every parameter in use is left to fit; a background term the fit left in its off state is not
        foreach (var p in layer.Parameters) p.Fit = true;
        bg.Einf.Fit = bg.Einf.Value > 1;
        bg.IRAmp.Fit = bg.IRAmp.Value > 0;
        if (bg.UVAmp.Value == 0)
        {
            bg.UVEn.SetValueSilently(new UniversalBackground().UVEn.Value);
            bg.UVAmp.Fit = bg.UVEn.Fit = false;
        }
        return layer.Oscillators.Count;
    }

    /// <summary>The ranges <see cref="AutoBuild"/> lets its parameters take.</summary>
    private sealed class Limits
    {
        private readonly double _dataMaxEv, _centerMin, _centerMax;

        public Limits(double lowEv, double dataMaxEv, double minBroadeningEv)
        {
            _dataMaxEv = dataMaxEv;
            _centerMin = Math.Max(0.1, lowEv - 1.0);          // an oscillator far outside the data is a pole
            _centerMax = dataMaxEv + 4.0;
            MinBroadening = minBroadeningEv > 0 ? minBroadeningEv : 0.05;
        }

        public double MinBroadening { get; }

        /// <summary>The background and the oscillators (or only <paramref name="only"/>), each with its range.</summary>
        public List<Free> Free(OscillatorParameters layer, bool irPole, OscillatorBase only = null)
        {
            var bg = layer.Background;
            var free = new List<Free>
            {
                Physical(layer, bg.Einf, _dataMaxEv), Physical(layer, bg.UVAmp, _dataMaxEv), Physical(layer, bg.UVEn, _dataMaxEv),
            };
            if (irPole) free.Add(Physical(layer, bg.IRAmp, _dataMaxEv));
            foreach (var osc in layer.Oscillators)
                if (only == null || ReferenceEquals(osc, only)) free.AddRange(Of(osc));
            return free;
        }

        /// <summary>
        /// False for a term the fit left at the edge of its range (an amplitude at zero or at its maximum, a center as
        /// far out as it may go, a Drude term without broadening, a Tauc-Lorentz gap at zero or above its peak): the
        /// reference does not support that term. Only a Gaussian may rest at the narrowest broadening; a Tauc-Lorentz
        /// pressed there came out degenerate in the cases tried (amplitude toward its maximum, gap toward the peak).
        /// </summary>
        public bool Sensible(OscillatorBase osc)
        {
            Parameter narrowest = (osc as GaussianOscillator)?.Br;
            foreach (var f in Of(osc))
            {
                double v = f.Parameter.Value;
                if (v >= f.Max || (v <= f.Min && !ReferenceEquals(f.Parameter, narrowest))) return false;
            }
            return osc is not TaucLorentzOscillator t || t.Eg.Value < t.En.Value;
        }

        private Free[] Of(OscillatorBase osc) => osc switch
        {
            GaussianOscillator g => new[]
            {
                Within(g.Amp, 0.0, g.Amp.Max), Within(g.Br, MinBroadening, g.Br.Max), Within(g.En, _centerMin, _centerMax),
            },
            TaucLorentzOscillator t => new[]
            {
                Within(t.Amp, t.Amp.Min, t.Amp.Max), Within(t.En, _centerMin, _centerMax),
                Within(t.Br, MinBroadening, 10.0), Within(t.Eg, 0.05, _centerMax),
            },
            DrudeOscillator d => new[] { Within(d.Ep, d.Ep.Min, d.Ep.Max), Within(d.Br, d.Br.Min, d.Br.Max) },
            _ => Array.Empty<Free>(),
        };

        private static Free Within(Parameter p, double min, double max) => new(p, Math.Max(p.Min, min), Math.Min(p.Max, max));
    }

    /// <summary>The terms worth trying next: (a new oscillator or null, whether the IR pole is fitted).</summary>
    private static IEnumerable<(OscillatorBase Term, bool IrPole)> Candidates(
        OscillatorParameters layer, Reference reference, Limits limits, bool irPole)
    {
        int points = reference.Energy.Length;
        var energy = reference.Energy;
        var miss1 = new double[points];
        var miss2 = new double[points];
        for (int i = 0; i < points; i++)
        {
            double eps1 = layer.Background.DeltaEps1(energy[i]), eps2 = 0;
            foreach (var osc in layer.Oscillators)
            {
                var (d1, d2) = osc.EvaluateEpsilon(energy[i]);
                eps1 += d1; eps2 += d2;
            }
            miss1[i] = reference.Eps1[i] - eps1;
            miss2[i] = reference.Eps2[i] - eps2;
        }

        // free carriers absorb: a Drude term where the reference absorbs at its red end, the IR pole where it does not
        if (reference.Eps2[0] * reference.Weight2 > 1.0)
        {
            if (!layer.Oscillators.Exists(o => o is DrudeOscillator))
            {
                // its strength from ε₁ pulled down at the red end, or failing that from ε₂ pushed up there
                const double broadening = 0.2;
                double e = energy[0], shape = e * e + broadening * broadening;
                double plasmaSq = -miss1[0] * shape;
                if (!(plasmaSq > 0)) plasmaSq = miss2[0] * e * shape / broadening;
                yield return (new DrudeOscillator(Math.Sqrt(Math.Max(plasmaSq, 0.25)), broadening, enabled: true), irPole);
            }
        }
        else if (!irPole) yield return (null, true);

        // absorption bands: the stretches of the data where ε₂ falls short, those that weigh most in the misfit
        var stretches = new List<(double Weight, int Top)>();
        for (int i = 0; i < points;)
        {
            if (!(miss2[i] * reference.Weight2 > 1.0)) { i++; continue; }
            int highest = i;
            double weight = 0;
            for (; i < points && miss2[i] * reference.Weight2 > 1.0; i++)
            {
                weight += miss2[i] * miss2[i];
                if (miss2[i] > miss2[highest]) highest = i;
            }
            stretches.Add((weight, highest));
        }
        stretches.Sort((a, b) => b.Weight.CompareTo(a.Weight));

        for (int s = 0; s < Math.Min(PlacesTried, stretches.Count); s++)
        {
            // a band at the highest point; its width from the half-height points (a band cut off by the end of the
            // data shows one side only)
            int top = stretches[s].Top, left = top, right = top;
            double height = miss2[top];
            while (left > 0 && miss2[left] > 0.5 * height) left--;
            while (right < points - 1 && miss2[right] > 0.5 * height) right++;
            double below = energy[top] - energy[left], above = energy[right] - energy[top];
            double width = Math.Clamp(top == points - 1 ? 2 * below : top == 0 ? 2 * above : below + above, limits.MinBroadening, 3.0);
            double center = energy[top];

            var gaussian = new GaussianOscillator(1.0, width, center, enabled: true);
            yield return (Scaled(gaussian, gaussian.Amp, center, height), irPole);
            var taucLorentz = new TaucLorentzOscillator(1.0, width, center, Math.Max(center - width, 0.1), enabled: true);
            yield return (Scaled(taucLorentz, taucLorentz.Amp, center, height), irPole);
        }
    }

    /// <summary>The oscillator with its amplitude set so its ε₂ at <paramref name="atEv"/> is <paramref name="height"/>.</summary>
    private static OscillatorBase Scaled(OscillatorBase unit, Parameter amp, double atEv, double height)
    {
        double unitHeight = unit.EvaluateEpsilon(atEv).de2;
        if (unitHeight > 0) amp.SetValueSilently(Math.Clamp(height / unitHeight, amp.Min, amp.Max));
        return unit;
    }

    private static void Copy(OscillatorParameters from, OscillatorParameters to)
    {
        to.Background.Einf.SetValueSilently(from.Background.Einf.Value);
        to.Background.UVAmp.SetValueSilently(from.Background.UVAmp.Value);
        to.Background.UVEn.SetValueSilently(from.Background.UVEn.Value);
        to.Background.IRAmp.SetValueSilently(from.Background.IRAmp.Value);
        to.Oscillators.Clear();
        to.Oscillators.AddRange(from.Oscillators);
    }

    /// <summary>The step −(JᵀJ + damping·diag)⁻¹·Jᵀr over the moving parameters (Cholesky); null when not positive definite.</summary>
    private static double[] DampedStep(double[,] normal, double[] gradient, List<int> moving, double damping)
    {
        int n = moving.Count;
        var l = new double[n, n];
        for (int a = 0; a < n; a++)
        {
            for (int b = 0; b <= a; b++)
            {
                double s = normal[moving[a], moving[b]];
                if (a == b) s *= 1 + damping;
                for (int k = 0; k < b; k++) s -= l[a, k] * l[b, k];
                if (a == b)
                {
                    if (!(s > 0)) return null;
                    l[a, a] = Math.Sqrt(s);
                }
                else l[a, b] = s / l[b, b];
            }
        }

        var step = new double[n];
        for (int a = 0; a < n; a++)
        {
            double s = -gradient[moving[a]];
            for (int k = 0; k < a; k++) s -= l[a, k] * step[k];
            step[a] = s / l[a, a];
        }
        for (int a = n - 1; a >= 0; a--)
        {
            double s = step[a];
            for (int k = a + 1; k < n; k++) s -= l[k, a] * step[k];
            step[a] = s / l[a, a];
        }
        return step;
    }

    /// <summary>The layer's ε on the reference points, kept term by term (the background, then each oscillator) so a
    /// changed parameter costs one term's evaluation.</summary>
    private sealed class Work
    {
        private readonly OscillatorParameters _layer;
        private readonly Reference _reference;
        private readonly int _points;
        private readonly double[][] _eps1, _eps2;        // per term, as last kept
        private readonly double[][] _trial1, _trial2;    // per term, of the step being tried
        private readonly bool[] _fitted;                 // terms with a fitted parameter
        private readonly double[] _scratch1, _scratch2;
        private double[] _residual, _trialResidual;

        public Work(OscillatorParameters layer, Reference reference)
        {
            _layer = layer;
            _reference = reference;
            _points = reference.Energy.Length;
            int terms = 1 + layer.Oscillators.Count;
            _eps1 = new double[terms][]; _eps2 = new double[terms][];
            _trial1 = new double[terms][]; _trial2 = new double[terms][];
            for (int t = 0; t < terms; t++)
            {
                _eps1[t] = new double[_points]; _eps2[t] = new double[_points];
                _trial1[t] = new double[_points]; _trial2[t] = new double[_points];
            }
            _fitted = new bool[terms];
            _scratch1 = new double[_points]; _scratch2 = new double[_points];
            _residual = new double[2 * _points];
            _trialResidual = new double[2 * _points];
        }

        /// <summary>Weight1·Δε₁ on every point, then Weight2·Δε₂, as last kept.</summary>
        public double[] Residual => _residual;

        /// <summary>0 for a background parameter, 1 + the oscillator's index otherwise; the term is marked as fitted.</summary>
        public int TermOf(Parameter p)
        {
            int term = 0;
            for (int k = 0; k < _layer.Oscillators.Count && term == 0; k++)
                foreach (var q in _layer.Oscillators[k].Parameters)
                    if (ReferenceEquals(q, p)) term = k + 1;
            _fitted[term] = true;
            return term;
        }

        private void Evaluate(int t, double[] eps1, double[] eps2)
        {
            if (t == 0)
            {
                for (int i = 0; i < _points; i++) { eps1[i] = _layer.Background.DeltaEps1(_reference.Energy[i]); eps2[i] = 0; }
                return;
            }
            var osc = _layer.Oscillators[t - 1];
            if (osc.Enabled) osc.EvaluateEpsilon(_reference.Energy, eps1, eps2);
            else { Array.Clear(eps1); Array.Clear(eps2); }
        }

        /// <summary>Evaluates every term with the parameters as they are; returns Σ residual².</summary>
        public double EvaluateAll()
        {
            for (int t = 0; t < _eps1.Length; t++) Evaluate(t, _eps1[t], _eps2[t]);
            return Residuals(trial: false, _residual);
        }

        /// <summary>Σ residual² with the fitted parameters as they are now set; <see cref="KeepTrial"/> keeps that state.</summary>
        public double TrialCost()
        {
            for (int t = 0; t < _fitted.Length; t++)
                if (_fitted[t]) Evaluate(t, _trial1[t], _trial2[t]);
            return Residuals(trial: true, _trialResidual);
        }

        public void KeepTrial()
        {
            for (int t = 0; t < _fitted.Length; t++)
            {
                if (!_fitted[t]) continue;
                (_eps1[t], _trial1[t]) = (_trial1[t], _eps1[t]);
                (_eps2[t], _trial2[t]) = (_trial2[t], _eps2[t]);
            }
            (_residual, _trialResidual) = (_trialResidual, _residual);
        }

        /// <summary>d(residual)/d(parameter) for a parameter of term <paramref name="t"/> that is moved by h.</summary>
        public void Derivative(int t, double h, double[] column)
        {
            Evaluate(t, _scratch1, _scratch2);
            for (int i = 0; i < _points; i++)
            {
                column[i] = _reference.Weight1 * (_scratch1[i] - _eps1[t][i]) / h;
                column[_points + i] = _reference.Weight2 * (_scratch2[i] - _eps2[t][i]) / h;
            }
        }

        private double Residuals(bool trial, double[] residual)
        {
            double cost = 0;
            for (int i = 0; i < _points; i++)
            {
                double sum1 = 0, sum2 = 0;
                for (int t = 0; t < _eps1.Length; t++)
                {
                    bool fromTrial = trial && _fitted[t];
                    sum1 += fromTrial ? _trial1[t][i] : _eps1[t][i];
                    sum2 += fromTrial ? _trial2[t][i] : _eps2[t][i];
                }
                double r1 = _reference.Weight1 * (sum1 - _reference.Eps1[i]);
                double r2 = _reference.Weight2 * (sum2 - _reference.Eps2[i]);
                residual[i] = r1;
                residual[_points + i] = r2;
                cost += r1 * r1 + r2 * r2;
            }
            return double.IsFinite(cost) ? cost : double.PositiveInfinity;
        }
    }
}
