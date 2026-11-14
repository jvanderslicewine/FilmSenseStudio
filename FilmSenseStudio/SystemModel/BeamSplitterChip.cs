#nullable enable
using System;
using System.Linq;
using System.Numerics;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FilmSenseStudio.SystemModel;

/// <summary>How a beam splitter's reflection/transmission enters the instrument matrix.</summary>
public enum BeamSplitterForm
{
    /// <summary>As FS-1: a diattenuator from the intensities, with s₂ and s₃ scaled by √(Rp·Rs) (no phase).</summary>
    Fs1Compatible,

    /// <summary>Full Mueller matrix: the p·s* cross term carries the phase and the depolarization of the incoherent
    /// backside sum (what a contamination layer changes).</summary>
    Full,
}

/// <summary>
/// One beam splitter modeled as a sample: a plate (substrate + optional films on the front, <see cref="ModelObject.Layers"/>,
/// and back, <see cref="ModelObject.BacksideLayers"/>) with incoherent backside reflections. Its angle of incidence and
/// azimuth are system parameters; the chip holds only the optics. The default plate is FS-1's: fused silica with
/// n = 1.4476 + 0.003657·(1000/λ)², bare, evaluated at the LED peak.
/// </summary>
public sealed class BeamSplitterChip
{
    public string Name { get; set; } = "BS1";
    public ModelObject Model { get; set; } = CreateBareModel();
    public BeamSplitterForm Form { get; set; } = BeamSplitterForm.Fs1Compatible;

    /// <summary>Average over the LED lineshape instead of evaluating at the LED peak (FS-1 uses the peak).</summary>
    public bool AverageOverLed { get; set; }

    public static ModelObject CreateBareModel()
    {
        var p = new CauchyParameters();
        p.A.Value = 1.4476; p.B.Value = 0.003657; p.C.Value = 0; p.kAmp.Value = 0;
        foreach (var q in new[] { p.A, p.B, p.C, p.kAmp, p.Exp, p.Eg }) q.Fit = false;
        var m = new ModelObject
        {
            IncludeBacksideReflection = true,
            RoughnessStealingEnabled = false,
            LedCorrectionEnabled = false,
        };
        m.BacksidePercent.Value = 100;
        m.Layers.Add(LayerFactory.CreateSubstrate(new CauchyModel(p), "Fused silica"));
        return m;
    }
}

/// <summary>Mueller elements of one beam-splitter pass in the beam splitter's frame: s0' = P·s0 + M·s1,
/// s1' = M·s0 + P·s1, s2' = C·s2 − D·s3, s3' = D·s2 + C·s3.</summary>
public readonly record struct PassMueller(double P, double M, double C, double D);

/// <summary>
/// Evaluates a <see cref="BeamSplitterChip"/>'s reflection and transmission at the LEDs. Optical constants are cached
/// per LED (and per lineshape node when averaging); call <see cref="Refresh"/> after the chip's parameters change.
/// </summary>
public sealed class BeamSplitterOptics
{
    private readonly BeamSplitterChip _chip;
    private readonly double[][] _nodes;     // per LED: wavelengths
    private readonly double[][] _weights;   // per LED: normalized weights
    private Complex[][][] _n = Array.Empty<Complex[][]>();    // [led][node][layer]
    private Complex[][][] _ne = Array.Empty<Complex[][]>();

    public BeamSplitterOptics(BeamSplitterChip chip, double[] wavelengths, LedLineshape[]? lineshapes)
    {
        _chip = chip;
        int nLed = wavelengths.Length;
        _nodes = new double[nLed][];
        _weights = new double[nLed][];
        for (int i = 0; i < nLed; i++)
        {
            if (chip.AverageOverLed && lineshapes != null && i < lineshapes.Length)
            {
                var (w, wt) = lineshapes[i].GenerateQuadrature(LedQuadratureDensity.FilmSense);
                double sum = wt.Sum();
                _nodes[i] = w;
                _weights[i] = wt.Select(x => x / sum).ToArray();
            }
            else
            {
                _nodes[i] = new[] { wavelengths[i] };
                _weights[i] = new[] { 1.0 };
            }
        }
        Refresh();
    }

    /// <summary>Re-evaluates the chip's optical constants (after its parameters changed).</summary>
    public void Refresh()
    {
        int nLed = _nodes.Length;
        var all = _nodes.SelectMany(w => w).ToArray();
        var (n, ne) = Optimize.LayerConstants(_chip.Model, all);
        int layers = n.Length;
        var byLed = new Complex[nLed][][];
        var byLedE = new Complex[nLed][][];
        int at = 0;
        for (int i = 0; i < nLed; i++)
        {
            int q = _nodes[i].Length;
            byLed[i] = new Complex[q][];
            byLedE[i] = new Complex[q][];
            for (int k = 0; k < q; k++, at++)
            {
                byLed[i][k] = new Complex[layers];
                byLedE[i][k] = new Complex[layers];
                for (int l = 0; l < layers; l++)
                {
                    byLed[i][k][l] = n[l][at];
                    byLedE[i][k][l] = ne[l] != null ? ne[l][at] : Complex.Zero;
                }
            }
        }
        // Swapped in complete: the graphs may evaluate on the UI thread while a fit refreshes on its own.
        _n = byLed;
        _ne = byLedE;
    }

    /// <summary>Reflection and transmission at LED <paramref name="led"/> and angle of incidence <paramref name="aoiDeg"/>.</summary>
    public void Evaluate(int led, double aoiDeg, out PassMueller reflection, out PassMueller transmission)
    {
        double rpp = 0, rss = 0, tpp = 0, tss = 0;
        Complex rps = Complex.Zero, tps = Complex.Zero;
        var nodes = _nodes[led];
        for (int k = 0; k < nodes.Length; k++)
        {
            Optimize.ComputePlateCoherency(_chip.Model, aoiDeg, nodes[k], _n[led][k], _ne[led][k],
                out double a, out double b, out Complex c, out double d, out double e, out Complex f);
            double w = _weights[led][k];
            if (nodes.Length == 1) { rpp = a; rss = b; rps = c; tpp = d; tss = e; tps = f; break; }
            rpp += w * a; rss += w * b; rps += w * c; tpp += w * d; tss += w * e; tps += w * f;
        }
        reflection = Pass(rpp, rss, rps);
        transmission = Pass(tpp, tss, tps);
    }

    // FS-1 (BSMulR/BSMulT): p = .5*(Rp+Rs), m = .5*(Rp-Rs), sqr = sqrt(Rp*Rs) on s2 and s3.
    // Full: the plate's Mueller matrix in FS-1's sample convention (C = Re(p·s*), S = Im(p·s*)), transposed because the
    // instrument rows are analysis vectors built by propagating from the detector back through the optics.
    private PassMueller Pass(double pp, double ss, Complex ps) => _chip.Form == BeamSplitterForm.Fs1Compatible
        ? new PassMueller(.5 * (pp + ss), .5 * (pp - ss), Math.Sqrt(pp * ss), 0)
        : new PassMueller(.5 * (pp + ss), .5 * (pp - ss), ps.Real, ps.Imaginary);
}
