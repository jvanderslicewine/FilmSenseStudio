#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// KK-consistent B-spline material. eps2(E) is a cubic basis-spline (B-spline) over fixed control-point
/// energies; the control values are the fit parameters. A B-spline (not an interpolating cubic) is used
/// deliberately: its basis functions are non-negative and sum to one, so the curve lies in the convex
/// hull of its control values - eps2 stays >= 0 whenever the control values are >= 0 - and the cubic
/// basis is C2-continuous. eps2 is linear in the control values, so the fit is well-conditioned.
///
/// eps1 is recovered from eps2 by a numerical Kramers-Kronig transform plus an eps-infinity offset when
/// <see cref="BSplineParameters.KkConsistent"/> is true (the default); otherwise an independent eps1
/// B-spline is used. The transparent-region eps1 curvature comes from EpsInf plus the KK contribution
/// of the few non-zero eps2 nodes near the band edge, so eps2 can be held at zero across the
/// transparent region while eps1 still disperses correctly. Control nodes extend a few spacings beyond
/// the measured spectrum so the KK integral and band edges are anchored. (n, k) are derived from
/// (eps1, eps2) on demand.
/// </summary>
public sealed class BSplineModel : IMaterialModel
{
    private const double EvNm = 1239.84193;
    private const int Degree = 3;

    [JsonProperty("Params")]
    public BSplineParameters Params { get; set; } = new BSplineParameters();

    [JsonConstructor]
    public BSplineModel([JsonProperty("Params")] BSplineParameters @params)
    {
        Params = @params ?? new BSplineParameters();
    }

    public BSplineModel() : this(new BSplineParameters()) { }

    public MaterialType MaterialType => MaterialType.BSpline;

    [JsonIgnore]
    public string DisplayName => Params.KkConsistent ? "B-Spline (KK)" : "B-Spline (n,k)";

    public bool HasEditableParameters => true;

    /// <summary>
    /// Builds a B-spline whose control nodes span [minEv, maxEv] at <paramref name="spacingEv"/>, plus
    /// FIVE anchor nodes beyond each end of the spectrum (Johs &amp; Hale, pss (a) 205, 715 (2008), §4):
    /// the outer anchors act as "external basis functions" carrying absorption outside the measured
    /// range - without them the KK transform of an eps2 that stops at the data edge produces spurious
    /// eps1 structure there - and the outermost ones tie eps2 smoothly off to zero (a discontinuous
    /// termination has no KK transform). All eps2 nodes start at zero (transparent); the caller frees
    /// and fits them from the transparent edge toward the UV.
    /// </summary>
    public static BSplineModel CreateDefault(double minEv = 1.0, double maxEv = 6.5, double spacingEv = 0.25, bool kkConsistent = true)
    {
        if (!(spacingEv > 0)) spacingEv = 0.25;
        if (!(maxEv > minEv)) { minEv = 1.0; maxEv = 6.5; }

        // Five anchor nodes outside the spectrum on both sides (external basis + smooth tie-off).
        double margin = 5.0 * spacingEv;
        double lo = Math.Max(0.05, minEv - margin);
        double hi = maxEv + margin;
        int k = Math.Max(Degree + 1, (int)Math.Round((hi - lo) / spacingEv) + 1);

        var p = new BSplineParameters { KkConsistent = kkConsistent, NodeSpacingEv = spacingEv };
        var energies = new double[k];
        for (int i = 0; i < k; i++)
        {
            double e = lo + (hi - lo) * i / (k - 1);
            energies[i] = e;
            string at = e.ToString("F2") + "eV";
            p.Eps2Nodes.Add(new Parameter($"E2_{i}", 0.0, false, 0.0, 50.0, 0, at));
            p.Eps1Nodes.Add(new Parameter($"E1_{i}", 0.0, false, -20.0, 50.0, 0, at));
        }

        p.NodeEnergies = energies;
        return new BSplineModel(p);
    }

    /// <summary>
    /// Seeds a B-spline from an existing dispersion (e.g. a Cauchy transparent fit, or point-by-point
    /// n,k): each node's eps2 is sampled from the source eps2 = 2 n k and eps1 from eps1 = n^2 - k^2,
    /// and EpsInf is anchored to the lowest-energy (transparent) node. The transparent nodes therefore
    /// come straight from the Cauchy fit, as intended for the convert-then-fit-to-UV workflow.
    /// </summary>
    public static BSplineModel SeedFromDispersion(IMaterialModel source, double minEv, double maxEv, double spacingEv, bool kkConsistent = true)
    {
        var model = CreateDefault(minEv, maxEv, spacingEv, kkConsistent);
        if (source == null) return model;

        var nodes = model.Params.NodeEnergies;
        var wls = nodes.Select(e => EvNm / e).ToArray();
        var (nArr, kArr, _) = source.CalculateOpticalConstants(wls);
        for (int i = 0; i < nodes.Length; i++)
        {
            double n = double.IsFinite(nArr[i]) ? nArr[i] : 1.5;
            double kk = double.IsFinite(kArr[i]) ? Math.Max(0.0, kArr[i]) : 0.0;
            model.Params.Eps2Nodes[i].Value = Math.Max(0.0, 2.0 * n * kk);
            model.Params.Eps1Nodes[i].Value = n * n - kk * kk;
        }

        double n0 = double.IsFinite(nArr[0]) ? nArr[0] : 1.5;
        double k0 = double.IsFinite(kArr[0]) ? Math.Max(0.0, kArr[0]) : 0.0;
        model.Params.EpsInf.Value = n0 * n0 - k0 * k0;
        return model;
    }

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        if (wavelengths == null || wavelengths.Length == 0)
            throw new ArgumentException("wavelengths must be non-empty.");

        int W = wavelengths.Length;
        var n = new double[W];
        var k = new double[W];
        var Nc = new Complex[W];

        var nodes = Params.NodeEnergies;
        if (nodes == null || nodes.Length < Degree + 1 || Params.Eps2Nodes.Count != nodes.Length)
        {
            for (int i = 0; i < W; i++) { n[i] = 1.5; k[i] = 0.0; Nc[i] = new Complex(1.5, 0.0); }
            return (n, k, Nc);
        }

        var basis = new BSplineBasis(nodes, Degree);
        var e2Ctrl = Params.Eps2Nodes.Select(p => Math.Max(0.0, p.Value)).ToArray();

        var reqE = new double[W];
        for (int i = 0; i < W; i++) reqE[i] = EvNm / wavelengths[i];

        var eps2 = new double[W];
        for (int i = 0; i < W; i++) eps2[i] = Math.Max(0.0, basis.Eval(e2Ctrl, reqE[i]));

        var eps1 = new double[W];
        double epsInf = Params.EpsInf.Value;

        if (Params.KkConsistent)
        {
            // KK on a fine uniform grid spanning the node range (which already extends past the
            // spectrum), then interpolate back to the requested energies.
            double gLo = nodes[0];
            double gHi = nodes[nodes.Length - 1];
            int M = Math.Max(256, (int)((gHi - gLo) / 0.01));
            var gridE = new double[M];
            double hg = (gHi - gLo) / (M - 1);
            for (int i = 0; i < M; i++) gridE[i] = gLo + i * hg;

            var e2g = new double[M];
            for (int i = 0; i < M; i++) e2g[i] = Math.Max(0.0, basis.Eval(e2Ctrl, gridE[i]));

            var e1g = KramersKronig.Eps1FromEps2(gridE, e2g);
            for (int i = 0; i < W; i++) eps1[i] = epsInf + LinInterp(gridE, e1g, reqE[i]);
        }
        else if (Params.Eps1Nodes.Count == nodes.Length)
        {
            var e1Ctrl = Params.Eps1Nodes.Select(p => p.Value).ToArray();
            for (int i = 0; i < W; i++) eps1[i] = epsInf + basis.Eval(e1Ctrl, reqE[i]);
        }
        else
        {
            for (int i = 0; i < W; i++) eps1[i] = epsInf;
        }

        for (int i = 0; i < W; i++)
        {
            double e1 = eps1[i], e2 = eps2[i];
            double mag = Math.Sqrt(e1 * e1 + e2 * e2);
            double nn = Math.Sqrt(Math.Max(0.0, 0.5 * (mag + e1)));
            double kk = Math.Sqrt(Math.Max(0.0, 0.5 * (mag - e1)));
            n[i] = nn; k[i] = kk; Nc[i] = new Complex(nn, -kk);
        }

        return (n, k, Nc);
    }

    private static double LinInterp(double[] x, double[] y, double xi)
    {
        int n = x.Length;
        if (xi <= x[0]) return y[0];
        if (xi >= x[n - 1]) return y[n - 1];
        int lo = 0, hi = n - 1;
        while (hi - lo > 1) { int mid = (lo + hi) >> 1; if (x[mid] <= xi) lo = mid; else hi = mid; }
        double t = (xi - x[lo]) / (x[hi] - x[lo]);
        return y[lo] + t * (y[hi] - y[lo]);
    }
}

/// <summary>
/// Clamped cubic basis-spline (B-spline) evaluator (de Boor). Control points sit at the supplied
/// ascending energies with a clamped uniform knot vector, so the curve interpolates the end control
/// values and stays within the convex hull of all control values (non-negative basis, partition of
/// unity). Evaluation uses span-finding + the standard triangular basis-function algorithm, O(degree^2)
/// per point. Validated against naive Cox-de Boor to machine precision.
/// </summary>
internal sealed class BSplineBasis
{
    private readonly double[] _ctrlE;
    private readonly double[] _knots;
    private readonly int _p;
    private readonly int _k;

    public BSplineBasis(double[] ctrlEnergies, int degree)
    {
        _ctrlE = ctrlEnergies;
        _k = ctrlEnergies.Length;
        _p = Math.Min(degree, Math.Max(1, _k - 1));

        int m = _k + _p + 1;
        _knots = new double[m];
        double a = _ctrlE[0], b = _ctrlE[_k - 1];
        for (int i = 0; i <= _p; i++) { _knots[i] = a; _knots[m - 1 - i] = b; }
        for (int i = 1; i < _k - _p; i++)
            _knots[_p + i] = a + (b - a) * i / (_k - _p);
    }

    public double Eval(double[] ctrlV, double x)
    {
        if (_k == 0) return 0.0;
        if (x <= _ctrlE[0]) return ctrlV[0];
        if (x >= _ctrlE[_k - 1]) return ctrlV[_k - 1];

        int span = FindSpan(x);
        var nb = BasisFuns(span, x);
        double s = 0.0;
        for (int j = 0; j <= _p; j++) s += nb[j] * ctrlV[span - _p + j];
        return s;
    }

    private int FindSpan(double x)
    {
        int n = _k - 1;
        if (x >= _knots[n + 1]) return n;
        int lo = _p, hi = n + 1, mid = (lo + hi) / 2;
        while (x < _knots[mid] || x >= _knots[mid + 1])
        {
            if (x < _knots[mid]) hi = mid; else lo = mid;
            mid = (lo + hi) / 2;
        }

        return mid;
    }

    private double[] BasisFuns(int span, double x)
    {
        var nb = new double[_p + 1];
        var left = new double[_p + 1];
        var right = new double[_p + 1];
        nb[0] = 1.0;
        for (int j = 1; j <= _p; j++)
        {
            left[j] = x - _knots[span + 1 - j];
            right[j] = _knots[span + j] - x;
            double saved = 0.0;
            for (int r = 0; r < j; r++)
            {
                double denom = right[r + 1] + left[j - r];
                double temp = denom > 1e-15 ? nb[r] / denom : 0.0;
                nb[r] = saved + right[r + 1] * temp;
                saved = left[j - r] * temp;
            }

            nb[j] = saved;
        }

        return nb;
    }
}
