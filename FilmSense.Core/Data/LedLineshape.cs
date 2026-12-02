using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Data;

/// <summary>
/// Density of the LED-lineshape quadrature used by the forward model. Higher density resolves the
/// lineshape better; lower density makes fits (especially map fits) proportionally faster.
/// </summary>
public enum LedQuadratureDensity
{
    /// <summary>Step at most W/4 across the lineshape, minimum 9 points (FS Studio's original default).</summary>
    HighAccuracy = 0,

    /// <summary>Step at most W/2, minimum 7 points - roughly half the evaluations.</summary>
    Average = 1,

    /// <summary>Step at most W, minimum 5 points - roughly a quarter of the evaluations.</summary>
    Sparse = 2,

    /// <summary>
    /// FS-1's own "1001" bandwidth integration (FilmCalc.cpp modelCalcFS/cvInt): the lineshape spans
    /// P − W_L − 5·E_L … P + W_R + 5·E_R, the node count adapts to the stack's optical thickness, and
    /// the weights integrate a piecewise-quadratic lineshape against cubic interpolation of the model.
    /// </summary>
    FilmSense = 3,
}

/// <summary>
/// LED spectral lineshape parameters for one measurement wavelength.
/// The lineshape GE(x) is a piecewise continuous function of Gaussian and
/// exponential segments (Film Sense patent #9,354,118).
/// </summary>
public class LedLineshape
{
    /// <summary>Peak wavelength in nm.</summary>
    public double P { get; set; }

    /// <summary>Full width at half maximum in nm.</summary>
    public double W { get; set; }

    /// <summary>Left exponential decay constant in nm.</summary>
    public double E_L { get; set; }

    /// <summary>Right exponential decay constant in nm.</summary>
    public double E_R { get; set; }

    /// <summary>Left Gaussian/exponential mixing term. 1.0 = pure exponential, 2.0 = Gaussian.</summary>
    public double E_L2 { get; set; }

    /// <summary>Right Gaussian/exponential mixing term. 1.0 = pure exponential, 2.0 = Gaussian.</summary>
    public double E_R2 { get; set; }

    /// <summary>Symmetry parameter (-1 to 1). 0 = symmetric.</summary>
    public double S { get; set; }

    /// <summary>
    /// Evaluates the LED spectral lineshape GE(x) at wavelength x (nm).
    /// Returns the unnormalized spectral weight at x.
    /// </summary>
    public double Evaluate(double x)
    {
        if (W <= 0) return x == P ? 1.0 : 0.0;

        double K = Math.Sqrt(-Math.Log(0.5));
        double W_L = 0.5 * W * (1.0 - S);
        double W_R = 0.5 * W * (1.0 + S);
        double B = 0.5 * W * (1.0 - S * S);
        double A = 1.0;

        if (x < P - W_L)
        {
            double arg = (P - W_L - x) / E_L;
            if (arg <= 0) return 0.5 * A;
            return 0.5 * A * Math.Exp(-Math.Exp(E_L2 * Math.Log(arg)));
        }

        if (x > P + W_R)
        {
            double arg = (x - P - W_R) / E_R;
            if (arg <= 0) return 0.5 * A;
            return 0.5 * A * Math.Exp(-Math.Exp(E_R2 * Math.Log(arg)));
        }

        // Gaussian core
        double denom = (x - P) * S + B;
        if (Math.Abs(denom) < 1e-30) return A;
        double u = K * (x - P) / denom;
        return A * Math.Exp(-u * u);
    }

    /// <summary>
    /// The lineshape of an LED peaking at <paramref name="wavelength"/>, from the LEDs at <paramref name="peaks"/> with the
    /// shapes <paramref name="shapes"/> (parallel; an LED without a shape or a finite wavelength is skipped): each shape
    /// parameter (W, E_L, E_R, E_L2, E_R2, S) linear in wavelength between the two LEDs either side, the end LED's beyond
    /// them, and the peak P at <paramref name="wavelength"/>. At an LED's own wavelength it is that LED's shape, and it
    /// changes smoothly between LEDs (the nearest LED's shape would jump halfway). Null when no LED has a shape.
    /// </summary>
    public static LedLineshape? Interpolate(IReadOnlyList<double> peaks, IReadOnlyList<LedLineshape?> shapes, double wavelength)
    {
        LedLineshape? a = null, b = null;   // the nearest LEDs at or below, and at or above
        double wa = double.NegativeInfinity, wb = double.PositiveInfinity;
        for (int k = 0; k < peaks.Count && k < shapes.Count; k++)
        {
            double w = peaks[k];
            if (shapes[k] is not { } s || !double.IsFinite(w)) continue;
            if (w <= wavelength && w > wa) { wa = w; a = s; }
            if (w >= wavelength && w < wb) { wb = w; b = s; }
        }
        a ??= b;
        b ??= a;
        if (a is null || b is null) return null;
        double t = ReferenceEquals(a, b) || !(wb > wa) ? 0 : (wavelength - wa) / (wb - wa);
        double L(double x, double y) => x + t * (y - x);
        return new LedLineshape
        {
            P = wavelength, W = L(a.W, b.W), E_L = L(a.E_L, b.E_L), E_R = L(a.E_R, b.E_R),
            E_L2 = L(a.E_L2, b.E_L2), E_R2 = L(a.E_R2, b.E_R2), S = L(a.S, b.S),
        };
    }

    /// <summary>
    /// Generates sub-wavelengths spanning the lineshape and their normalized weights, using the
    /// density configured in Settings (default: FS-1 compatible integration).
    /// </summary>
    public (double[] wavelengths, double[] weights) GenerateQuadrature()
        => GenerateQuadrature(Services.AnalysisSettings.Current.LedQuadrature);

    /// <summary>
    /// Generates sub-wavelengths spanning the lineshape and their normalized weights.
    /// Limits are computed from where GE(x) drops to ~1% of peak on each side.
    /// Point count adapts so the step does not exceed the density's maximum (W/4 at high accuracy).
    /// </summary>
    public (double[] wavelengths, double[] weights) GenerateQuadrature(LedQuadratureDensity density, double opticalThicknessNm = 0.0)
    {
        if (W <= 0)
            return (new[] { P }, new[] { 1.0 });

        if (density == LedQuadratureDensity.FilmSense && E_L > 0 && E_R > 0)
            return GenerateFilmSenseQuadrature(opticalThicknessNm);
        if (density == LedQuadratureDensity.FilmSense)
            density = LedQuadratureDensity.HighAccuracy;

        (double stepDivisor, int minPoints) = density switch
        {
            LedQuadratureDensity.Average => (2.0, 7),
            LedQuadratureDensity.Sparse => (1.0, 5),
            _ => (4.0, 9),
        };

        double W_L = 0.5 * W * (1.0 - S);
        double W_R = 0.5 * W * (1.0 + S);

        const double threshold = 0.01;
        double logTerm = Math.Log(1.0 / (2.0 * threshold));

        double leftTailExtent = (E_L > 0 && E_L2 > 0)
            ? E_L * Math.Pow(logTerm, 1.0 / E_L2)
            : W;
        double rightTailExtent = (E_R > 0 && E_R2 > 0)
            ? E_R * Math.Pow(logTerm, 1.0 / E_R2)
            : W;

        double maxTailExtent = 3.0 * W;
        leftTailExtent = Math.Min(leftTailExtent, maxTailExtent);
        rightTailExtent = Math.Min(rightTailExtent, maxTailExtent);

        double xMin = Math.Max(100.0, P - W_L - leftTailExtent);
        double xMax = P + W_R + rightTailExtent;
        double totalSpan = xMax - xMin;

        double maxStep = W / stepDivisor;
        int numPoints = Math.Max(minPoints, (int)Math.Ceiling(totalSpan / maxStep) + 1);
        if (numPoints % 2 == 0) numPoints++;

        var wls = new double[numPoints];
        var wts = new double[numPoints];
        double step = totalSpan / (numPoints - 1);

        double sum = 0;
        for (int i = 0; i < numPoints; i++)
        {
            wls[i] = xMin + i * step;
            wts[i] = Evaluate(wls[i]);
            sum += wts[i];
        }

        if (sum > 0)
            for (int i = 0; i < numPoints; i++)
                wts[i] /= sum;

        return (wls, wts);
    }

    /// <summary>
    /// FS-1's adaptive node count for its "1001" bandwidth setting: F = (W + 5(E_L+E_R))·OT/P with OT the
    /// films' optical thickness Σ d·n at the LED peak; nc = 4500/P + 0.008F + 0.5√F, clamped to 4…100.
    /// </summary>
    public int FilmSenseNodeCount(double opticalThicknessNm)
    {
        double f = (W + 5.0 * (E_L + E_R)) * Math.Max(0.0, opticalThicknessNm) / P;
        int nc = (int)(4500.0 / P + 0.008 * f + 0.5 * Math.Sqrt(f));
        return Math.Clamp(nc, 4, 100);
    }

    /// <summary>
    /// Verbatim port of FS-1 modelCalcFS's weight build (nBW = 1001): nc equally spaced nodes over
    /// [P − W_L − 5E_L, P + W_R + 5E_R]; each node interval is split at the lineshape's segment
    /// breakpoints and integrated by <see cref="CvInt"/>. Weights are normalized to sum 1.
    /// </summary>
    private (double[] wavelengths, double[] weights) GenerateFilmSenseQuadrature(double opticalThicknessNm)
    {
        int nc = FilmSenseNodeCount(opticalThicknessNm);
        double brK = Math.Sqrt(-Math.Log(0.5)), ba = 0.5 * (1 - S * S);
        double et1 = W * (1 - S) * 0.5, et2 = W * (1 + S) * 0.5;
        double sw = P - et1 - 5 * E_L, sc = (nc - 1.0) / (W + 5 * E_L + 5 * E_R);

        var wls = new double[nc];
        var wt = new double[nc];
        for (int i = 0; i < nc; i++) wls[i] = sw + i / sc;

        var bp = new double[8];
        bp[0] = 3.5 * E_L * sc; bp[1] = bp[0] + 1.5 * E_L * sc;   // left exponential tail
        bp[2] = bp[1] + 0.7 * et1 * sc; bp[3] = bp[2] + 0.3 * et1 * sc;   // Gaussian left
        bp[4] = bp[3] + 0.3 * et2 * sc; bp[5] = bp[4] + 0.7 * et2 * sc;   // Gaussian right
        bp[6] = bp[5] + 1.5 * E_R * sc; bp[7] = bp[6] + 3.5 * E_R * sc + 1; // right tail (never hit)
        int nbp = 0;

        double Shape(double xIdx, int seg)
        {
            if (seg < 2) return 0.5 * Math.Exp(-Math.Exp(E_L2 * Math.Log((bp[1] - xIdx) / (E_L * sc))));
            if (seg > 5) return 0.5 * Math.Exp(-Math.Exp(E_R2 * Math.Log((xIdx - bp[5]) / (E_R * sc))));
            double x = (xIdx - bp[3]) / (W * sc);
            double t = brK * x / (x * S + ba);
            return Math.Exp(-t * t);
        }

        var y = new double[3];
        for (int i = 0; i < nc - 1; i++)
        {
            int end = i + 1; double start = i;
            while (end > bp[nbp])
            {
                for (int j = 0; j < 3; j++) y[j] = Shape(start + 0.5 * j * (bp[nbp] - start), nbp);
                CvInt(wt, nc, start, bp[nbp], y);
                start = bp[nbp]; nbp++;
            }
            for (int j = 0; j < 3; j++) y[j] = Shape(start + 0.5 * j * (end - start), nbp);
            CvInt(wt, nc, start, end, y);
        }

        double s = 0;
        for (int i = 0; i < nc; i++) s += wt[i];
        if (s != 0 && double.IsFinite(s))
            for (int i = 0; i < nc; i++) wt[i] /= s;
        return (wls, wt);
    }

    /// <summary>FS-1 cvInt: integrates the quadratic through y (at x1, mid, x2) against the cubic
    /// Lagrange basis of the 4 nodes around the interval, accumulating into those nodes' weights.</summary>
    private static void CvInt(double[] wt, int nWt, double x1, double x2, double[] y)
    {
        if (x2 == x1) return;
        int ix1 = (int)x1, iwt;
        if (ix1 < 1) { iwt = 0; x1 -= 1; x2 -= 1; }
        else if (ix1 >= nWt - 2) { iwt = ix1 - 2; x1 -= ix1 - 1; x2 -= ix1 - 1; }
        else { iwt = ix1 - 1; x1 -= ix1; x2 -= ix1; }

        double xa = 0.5 * (x1 + x2), xd = 0.5 * (x2 - x1), y1 = y[0], y2 = y[1], y3 = y[2];
        double c = (y3 - 2 * y2 + y1) / (2 * xd * xd);
        double b = (y3 - y1 - 4 * c * xa * xd) / (2 * xd);
        double a = y2 - b * xa - c * xa * xa;

        double x1_2 = x1 * x1, x2_2 = x2 * x2;
        double x1_3 = x1_2 * x1, x2_3 = x2_2 * x2, x1_4 = x1_3 * x1, x2_4 = x2_3 * x2;
        double x1_5 = x1_4 * x1, x2_5 = x2_4 * x2, x1_6 = x1_5 * x1, x2_6 = x2_5 * x2;

        x2 -= x1; x2_2 -= x1_2; x2_3 -= x1_3; x2_4 -= x1_4; x2_5 -= x1_5; x2_6 -= x1_6;
        x2_2 *= 1.0 / 2; x2_3 *= 1.0 / 3; x2_4 *= 1.0 / 4; x2_5 *= 1.0 / 5; x2_6 *= 1.0 / 6;

        wt[iwt + 0] += x2_2 * (-a / 3) + x2_3 * (0.5 * a - b / 3) + x2_4 * (-a / 6 + 0.5 * b - c / 3) + x2_5 * (-b / 6 + 0.5 * c) + x2_6 * (-c / 6);
        wt[iwt + 1] += x2 * a + x2_2 * (-0.5 * a + b) + x2_3 * (-1 * a - 0.5 * b + c) + x2_4 * (0.5 * a - b - 0.5 * c) + x2_5 * (0.5 * b - c) + x2_6 * (0.5 * c);
        wt[iwt + 2] += x2_2 * (a) + x2_3 * (0.5 * a + b) + x2_4 * (-0.5 * a + 0.5 * b + c) + x2_5 * (-0.5 * b + 0.5 * c) + x2_6 * (-0.5 * c);
        wt[iwt + 3] += x2_2 * (-a / 6) + x2_3 * (-b / 6) + x2_4 * (a / 6 - c / 6) + x2_5 * (b / 6) + x2_6 * (c / 6);
    }
}
