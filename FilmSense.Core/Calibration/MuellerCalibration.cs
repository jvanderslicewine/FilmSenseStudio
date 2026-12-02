#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Calibration;

/// <summary>
/// The Mueller matrix (MM) calibration, from the standard straight-through calibration's own procedure and data.
/// <para>
/// The standard calibration models the polarization state generator - the source polarizer at each of its NP positions,
/// and during calibration the waveplate knob at holder positions A–D - and the detector's instrument matrix, and fits them
/// to the calibration data after dividing every acquisition by its 4-detector average. That normalization discards one
/// thing a Mueller measurement needs and an ellipsometric one doesn't: how much light the generator delivers at each
/// polarizer position (the light entering the polarizer is partly polarized, so this differs from position to position).
/// </para>
/// <para>
/// The MM calibration keeps the standard model unchanged and recovers that brightness from the same raw data by linear
/// inversion: for every acquisition (set s, position j) the model predicts the detector intensities v for unit brightness;
/// the measured intensities I give c(s, j) = (v·I)/(v·v) = k_s · g_j, where k_s is the set's own factor (the waveplate's
/// transmission, the source drifting while the knob is moved) and g_j the position's brightness. The five sets give five
/// estimates of g; they are combined with the standard fit's set weights, and their spread is the check that the model
/// and the brightness explain the data.
/// </para>
/// A Mueller measurement then uses the incident states W_j = g_j · S_j, with S_j the standard model's polarizer states.
/// </summary>
public sealed class MuellerCalibration
{
    public int Leds { get; private init; }
    public int Positions { get; private init; }

    /// <summary>Per LED, the brightness at each polarizer position (mean 1).</summary>
    public double[][] Brightness { get; private init; } = Array.Empty<double[]>();

    /// <summary>Per LED and set, the brightness estimate from that set alone (mean 1), and the set's factor k_s (relative
    /// to the air set).</summary>
    public double[][][] SetBrightness { get; private init; } = Array.Empty<double[][]>();
    public double[][] SetFactor { get; private init; } = Array.Empty<double[]>();

    /// <summary>Per LED, the rms difference of the five sets' brightness from the combined one.</summary>
    public double[] Spread { get; private init; } = Array.Empty<double>();

    /// <summary>Per LED and set, the rms misfit of the model times the brightness to the raw intensities, relative to their mean.</summary>
    public double[][] ModelResidual { get; private init; } = Array.Empty<double[]>();

    /// <summary>Per LED, the brightness as the source's diattenuation before the polarizer: g ≈ 1 + a·cos2θ + b·sin2θ.</summary>
    public (double A, double B)[] SourceDiattenuation { get; private init; } = Array.Empty<(double, double)>();

    /// <summary>Self-check per LED and set: the calibration's own data reduced as Mueller measurements with this
    /// calibration, against the model's Mueller matrix (the waveplate, or identity for air): the largest element difference.</summary>
    public double[][] SelfCheck { get; private init; } = Array.Empty<double[]>();

    /// <summary>The standard fit's weights for the waveplate sets and the air set (FitSTCal, Gen4: 0.9 and 1.8).</summary>
    private const double WaveplateWeight = 0.9, AirWeight = 1.8;

    public static MuellerCalibration Compute(Fs1StraightThroughCalibration cal)
    {
        int nl = cal.Leds, np = cal.Positions, ns = Fs1StraightThroughCalibration.Sets;
        var brightness = new double[nl][];
        var setBrightness = new double[nl][][];
        var setFactor = new double[nl][];
        var spread = new double[nl];
        var modelRes = new double[nl][];
        var diat = new (double, double)[nl];
        var self = new double[nl][];

        const int air = Fs1StraightThroughCalibration.AirSet;
        for (int m = 0; m < nl; m++)
        {
            // An overloaded acquisition holds values below -1 (the standard fit weights it zero): a set with one is left out
            // of this LED's brightness; without the air set there is no MM calibration.
            var use = new bool[ns];
            for (int s = 0; s < ns; s++)
                use[s] = Enumerable.Range(0, np).All(j => cal.RawAt(s, j, m).All(x => x >= -1));
            if (!use[air])
                throw new FormatException($"LED {m + 1}'s straight-through air set overloaded: no MM calibration.");

            var c = new double[ns, np];
            var v = new double[ns, np][];
            for (int s = 0; s < ns; s++)
                for (int j = 0; j < np; j++)
                {
                    var src = cal.SourceState(m, j, polOffset: 0, applySourceRotation: false);   // CalcST's source
                    v[s, j] = cal.Intensities(m, cal.AtDetector(m, s, src));
                    if (!use[s]) continue;
                    var I = cal.RawAt(s, j, m);
                    double vi = 0, vv = 0;
                    for (int i = 0; i < 4; i++) { vi += v[s, j][i] * I[i]; vv += v[s, j][i] * v[s, j][i]; }
                    c[s, j] = vi / vv;
                }

            setBrightness[m] = new double[ns][];
            setFactor[m] = new double[ns];
            var k = new double[ns];
            for (int s = 0; s < ns; s++)
            {
                if (!use[s]) { setBrightness[m][s] = new double[np]; continue; }
                k[s] = Enumerable.Range(0, np).Average(j => c[s, j]);
                setBrightness[m][s] = Enumerable.Range(0, np).Select(j => c[s, j] / k[s]).ToArray();
            }
            if (Enumerable.Range(0, ns).Any(s => use[s] && !(k[s] > 0)))   // also NaN
                throw new FormatException($"LED {m + 1}'s brightness came out implausible (a set factor not positive).");
            for (int s = 0; s < ns; s++) setFactor[m][s] = use[s] ? k[s] / k[air] : 0;

            var g = new double[np];
            double wsum = 0;
            for (int s = 0; s < ns; s++)
            {
                if (!use[s]) continue;
                double w = s == air ? AirWeight : WaveplateWeight;
                for (int j = 0; j < np; j++) g[j] += w * setBrightness[m][s][j];
                wsum += w;
            }
            double gmean = 0;
            for (int j = 0; j < np; j++) { g[j] /= wsum; gmean += g[j]; }
            gmean /= np;
            for (int j = 0; j < np; j++)
            {
                g[j] /= gmean;
                if (!(g[j] > 0 && g[j] < 1e3))   // not positive, not finite, NaN
                    throw new FormatException($"LED {m + 1}'s brightness came out implausible.");
            }
            brightness[m] = g;

            double sq = 0;
            int nsq = 0;
            for (int s = 0; s < ns; s++)
                if (use[s])
                    for (int j = 0; j < np; j++) { sq += Math.Pow(setBrightness[m][s][j] - g[j], 2); nsq++; }
            spread[m] = Math.Sqrt(sq / nsq);

            // The model times the combined brightness (and the set factor) against the raw data.
            modelRes[m] = new double[ns];
            for (int s = 0; s < ns; s++)
            {
                if (!use[s]) continue;
                double r = 0, mean = 0;
                for (int j = 0; j < np; j++)
                {
                    var I = cal.RawAt(s, j, m);
                    for (int i = 0; i < 4; i++)
                    {
                        r += Math.Pow(I[i] - k[s] * g[j] * v[s, j][i], 2);
                        mean += Math.Abs(I[i]);
                    }
                }
                modelRes[m][s] = Math.Sqrt(r / (np * 4)) / (mean / (np * 4));
            }

            // Source diattenuation: g = c0 + a cos2θ + b sin2θ, θ the calibrated azimuth.
            diat[m] = FitHarmonic(g, cal.PolarizerAzimuth);

            // Self-check: each set reduced with this calibration vs the model's Mueller matrix.
            self[m] = new double[ns];
            for (int s = 0; s < ns; s++)
            {
                if (!use[s]) continue;
                var X = new double[np][];
                var W = new double[np][];
                for (int j = 0; j < np; j++)
                {
                    X[j] = cal.Detected(m, cal.RawAt(s, j, m));
                    var src = cal.SourceState(m, j, polOffset: 0, applySourceRotation: false);
                    W[j] = src.Select(x => x * g[j]).ToArray();
                }
                var M = SolveNormalized(X, W);
                // The model through the same 12-element solve: its full 4x4 matrix on the full states (the source's small
                // circular part folds into the three measured columns there exactly as it does in the data).
                var full = ModelMatrix(cal, m, s);
                var Xm = new double[np][];
                for (int j = 0; j < np; j++)
                {
                    Xm[j] = new double[4];
                    for (int i = 0; i < 4; i++) for (int col = 0; col < 4; col++) Xm[j][i] += full[i, col] * W[j][col];
                }
                var model = SolveNormalized(Xm, W);
                double worst = 0;
                for (int i = 0; i < 4; i++)
                    for (int col = 0; col < 3; col++)
                        if (i + col > 0) worst = Math.Max(worst, Math.Abs(M[i, col] - model[i, col]));
                self[m][s] = worst;
            }
        }

        return new MuellerCalibration
        {
            Leds = nl, Positions = np, Brightness = brightness, SetBrightness = setBrightness, SetFactor = setFactor,
            Spread = spread, ModelResidual = modelRes, SourceDiattenuation = diat, SelfCheck = self,
        };
    }

    /// <summary>A measurement's incident states with this calibration's brightness: S_j scaled by g_j, per LED (the
    /// instrument's own S_j are the standard model's states, calcNCS's vectors).</summary>
    public FsMuellerRaw Apply(FsMuellerRaw raw)
    {
        if (raw.MmCalibrated)
            throw new InvalidOperationException("The measurement's incident states already include the instrument's MM calibration.");
        if (raw.Positions.Count != Positions)
            throw new InvalidOperationException($"The measurement has {raw.Positions.Count} polarizer positions; the MM calibration has {Positions}.");
        var positions = new List<FsMuellerPosition>(raw.Positions.Count);
        for (int j = 0; j < raw.Positions.Count; j++)
        {
            var p = raw.Positions[j];
            var inc = new double[p.Incident.Length][];
            for (int m = 0; m < inc.Length; m++)
            {
                double g = m < Leds ? Brightness[m][j] : 1;
                inc[m] = p.Incident[m].Select(x => x * g).ToArray();
            }
            positions.Add(p with { Incident = inc });
        }
        return raw with { Positions = positions, MmCalibrated = true, Calibration = "MM calibration computed by FS Studio from the instrument's calibration files" };
    }

    /// <summary>The model's full 4×4 Mueller matrix of calibration set <paramref name="set"/> relative to the source: the
    /// waveplate followed by its rotary power for sets A–D, identity for air (the detector rotation is common to both and
    /// undone in the detected vectors).</summary>
    private static double[,] ModelMatrix(Fs1StraightThroughCalibration cal, int m, int set)
    {
        var M = new double[4, 4];
        if (set == Fs1StraightThroughCalibration.AirSet)
        {
            for (int i = 0; i < 4; i++) M[i, i] = 1;
            return M;
        }
        // The columns: the response to unit S0..S3 inputs (linear in the input, S0 passes unchanged).
        for (int col = 0; col < 4; col++)
        {
            var input = new double[4];
            input[col] = 1;
            var outp = WaveplateOnly(cal, m, set, input);
            for (int i = 0; i < 4; i++) M[i, col] = outp[i];
        }
        return M;
    }

    /// <summary>The waveplate and its rotary power on a Stokes vector (as <see cref="Fs1StraightThroughCalibration.AtDetector"/>
    /// without the detector rotation), linear in the input including S0.</summary>
    private static double[] WaveplateOnly(Fs1StraightThroughCalibration cal, int m, int set, double[] sIn)
    {
        double s1 = sIn[1], s2 = sIn[2], s3 = sIn[3];
        double ret = cal.Retardance[m] * Math.PI / 180;
        const double wt = .045 * .045;
        double cr = (Math.Cos(ret) + wt * Math.Cos(3 * ret)) / (1 + wt);
        double sr = (Math.Sin(ret) + wt * Math.Sin(3 * ret)) / (1 + wt);
        double ca = (cal.HolderAzimuth[set] + cal.AxisOffset[m]) * Math.PI / 180;
        double cR = Math.Cos(2 * ca), sR = Math.Sin(2 * ca), sR2 = sR * sR, cR2 = cR * cR;
        double S1 = -s3 * sR * sr + (cr * sR2 + cR2) * s1 - (cR * cr * sR - cR * sR) * s2;
        double S2 = s3 * cR * sr - (cR * cr * sR - cR * sR) * s1 + (cR2 * cr + sR2) * s2;
        double S3 = s1 * sR * sr - s2 * cR * sr + s3 * cr;
        double a = 2 * cal.RotaryPower[m] * Math.PI / 180, crp = Math.Cos(a), srp = Math.Sin(a);
        return new[] { sIn[0], crp * S1 - srp * S2, crp * S2 + srp * S1, S3 };
    }

    /// <summary>Least squares X_j = M·W_j[0..2] over the positions, normalized by M[0,0].</summary>
    internal static double[,] SolveNormalized(double[][] X, double[][] W)
    {
        var a = new double[3, 3];
        var b = new double[4, 3];
        for (int j = 0; j < X.Length; j++)
        {
            for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) a[r, c] += W[j][r] * W[j][c];
            for (int r = 0; r < 4; r++) for (int c = 0; c < 3; c++) b[r, c] += X[j][r] * W[j][c];
        }
        var ai = Invert3(a);
        var M = new double[4, 3];
        for (int r = 0; r < 4; r++) for (int c = 0; c < 3; c++) for (int t = 0; t < 3; t++) M[r, c] += b[r, t] * ai[t, c];
        double n = M[0, 0];
        for (int r = 0; r < 4; r++) for (int c = 0; c < 3; c++) M[r, c] /= n;
        return M;
    }

    private static (double, double) FitHarmonic(double[] g, double[] azimuthDeg)
    {
        var a = new double[3, 3];
        var y = new double[3];
        for (int j = 0; j < g.Length; j++)
        {
            double t = 2 * azimuthDeg[j] * Math.PI / 180;
            double[] f = { 1, Math.Cos(t), Math.Sin(t) };
            for (int r = 0; r < 3; r++) { y[r] += f[r] * g[j]; for (int c = 0; c < 3; c++) a[r, c] += f[r] * f[c]; }
        }
        var ai = Invert3(a);
        var x = new double[3];
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) x[r] += ai[r, c] * y[c];
        return (x[1] / x[0], x[2] / x[0]);
    }

    private static double[,] Invert3(double[,] a)
    {
        double c00 = a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1], c01 = a[1, 2] * a[2, 0] - a[1, 0] * a[2, 2], c02 = a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0];
        double det = a[0, 0] * c00 + a[0, 1] * c01 + a[0, 2] * c02;
        return new double[,]
        {
            { c00 / det, (a[0, 2] * a[2, 1] - a[0, 1] * a[2, 2]) / det, (a[0, 1] * a[1, 2] - a[0, 2] * a[1, 1]) / det },
            { c01 / det, (a[0, 0] * a[2, 2] - a[0, 2] * a[2, 0]) / det, (a[0, 2] * a[1, 0] - a[0, 0] * a[1, 2]) / det },
            { c02 / det, (a[0, 1] * a[2, 0] - a[0, 0] * a[2, 1]) / det, (a[0, 0] * a[1, 1] - a[0, 1] * a[1, 0]) / det },
        };
    }
}
